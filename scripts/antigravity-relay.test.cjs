const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const http2 = require('node:http2');
const net = require('node:net');
const vm = require('node:vm');
const { EventEmitter } = require('node:events');
const { PassThrough } = require('node:stream');
const { test } = require('node:test');
const path = require('node:path');

// Exercise the production embedded script, with controlled upstream failures.
const source = fs.readFileSync(path.join(__dirname, '../AppProxyHelper/AntigravityCloudCodeRelay.cs'), 'utf8')
  .split('public const string ScriptContent = """')[1].split('""";')[0]
  .replace(/^        /gm, '');
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
const reset = () => Object.assign(new Error('socket hang up'), { code: 'ECONNRESET' });

async function fixture(t, behavior, localUpstream, tunnel) {
  const attempts = [];
  const logs = [];
  let server;
  vm.runInNewContext(source, {
    require(name) {
      if (name === 'http') return { createServer(handler) { server = http.createServer(handler); return server; } };
      if (name === 'fs') return { appendFile(_path, line, callback) { logs.push(line); callback(); } };
      if (tunnel && name === 'tls') return { connect({socket, ALPNProtocols}) {
        assert.deepEqual([...ALPNProtocols], ['h2', 'http/1.1']);
        socket.alpnProtocol = tunnel.protocol;
        setImmediate(() => socket.emit('secureConnect'));
        return socket;
      } };
      if (tunnel && name === 'https') return require('https');
      if (name === 'https') return { request(options, respond) {
        if (localUpstream) return http.request({
          host: '127.0.0.1', port: localUpstream.address().port,
          path: options.path, method: options.method, headers: options.headers,
        }, respond);
        const req = new EventEmitter();
        req.setTimeout = () => {};
        req.destroy = () => {};
        req.end = body => {
          attempts.push({ options, body: Buffer.from(body) });
          req.emit('finish');
          setImmediate(() => behavior(req, respond, attempts.length));
        };
        return req;
      } };
      return require(name);
    },
    process: { env: { RELAY_PORT: '0', EASYPROXY_RETRY_BASE_DELAY_MS: '20',
      EASYPROXY_STREAM_HTTP2: tunnel ? '1' : '0', EASYPROXY_HTTP_PROXY: tunnel?.proxy } },
    __dirname, Buffer, URL, setTimeout, clearTimeout,
    setInterval: (fn, ms) => setInterval(fn, ms / 200), clearInterval,
  });
  if (!server.listening) await new Promise(resolve => server.once('listening', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  function request(route = '/v1internal:streamGenerateContent?alt=sse', body = '{"prompt":"test"}') {
    return new Promise((resolve, reject) => {
      const req = http.request({ host: '127.0.0.1', port: server.address().port, path: route, method: 'POST' }, res => {
        let data = '';
        res.on('data', chunk => { data += chunk; });
        res.on('end', () => resolve({ status: res.statusCode, data }));
        res.on('error', reject);
      });
      req.on('error', reject);
      req.end(body);
    });
  }
  return { attempts, request, server, logs };
}
function success(respond, body = 'data: done\n\n', statusCode = 200) {
  const res = new PassThrough();
  res.statusCode = statusCode;
  res.headers = { 'content-type': 'text/event-stream' };
  respond(res);
  res.end(body);
}

function interrupt(respond, error = reset()) {
  const res = new PassThrough();
  res.statusCode = 200;
  res.headers = { 'content-type': 'text/event-stream' };
  respond(res);
  res.destroy(error);
}

// Use real CONNECT, HTTP/2 frames and flow control. Only TLS negotiation is stubbed.
async function viaProxy(t, protocol, handler) {
  const origin = protocol === 'h2' ? http2.createServer() : http.createServer();
  origin.on(protocol === 'h2' ? 'stream' : 'request', handler);
  origin.on('sessionError', () => {});
  const proxy = http.createServer();
  proxy.on('connect', (req, socket) => {
    assert.equal(req.url, 'daily-cloudcode-pa.googleapis.com:443');
    const target = net.connect(origin.address().port, '127.0.0.1', () => {
      socket.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      socket.pipe(target).pipe(socket);
    });
    for (const s of [socket, target]) {
      s.on('error', () => s.destroy());
      s.on('close', () => { socket.destroy(); target.destroy(); });
    }
  });
  for (const server of [origin, proxy]) {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    t.after(() => server.close());
  }
  return fixture(t, null, null, { protocol, proxy: 'http://127.0.0.1:' + proxy.address().port });
}

test('HTTP/2 PING keeps a paused stream alive without changing the request or response', {timeout: 4000}, async t => {
  const body = 'x'.repeat(1443703);
  let pings = 0;
  const f = await viaProxy(t, 'h2', (stream, headers) => {
    assert.equal(headers[':path'], '/v1internal:streamGenerateContent?alt=sse');
    assert.equal(headers[':authority'], 'daily-cloudcode-pa.googleapis.com');
    assert.equal(headers[':method'], 'POST');
    let received = '';
    stream.on('data', chunk => { received += chunk; });
    stream.on('end', () => {
      assert.equal(received, body);
      stream.respond({ ':status': 200, 'content-type': 'text/event-stream' });
      stream.write('data: one\n\n');
      stream.session.on('ping', () => {
        if (++pings === 3) stream.end('data: two\n\n');
      });
    });
  });
  assert.deepEqual(await f.request(undefined, body), {status: 200, data: 'data: one\n\ndata: two\n\n'});
  assert.match(f.logs.join(''), /stream complete .*protocol=h2 pingAcks=[1-9]/);
});
test('HTTP/2 reset before data recovers, partial reset does not replay', {timeout: 4000}, async t => {
  let calls = 0;
  const f = await viaProxy(t, 'h2', stream => {
    stream.resume();
    stream.on('end', () => {
      stream.respond({ ':status': 200 });
      if (++calls === 2) return stream.end('recovered');
      if (calls > 2) stream.write('partial');
      // Tear down the entire connection. ServerStream.close() can send a
      // normal END_STREAM when the server has already consumed the POST.
      setTimeout(() => stream.session.destroy(), 20);
    });
  });
  assert.deepEqual(await f.request(), {status: 200, data: 'recovered'});
  await assert.rejects(f.request());
  await pause(100);
  assert.equal(calls, 3);
});
test('ALPN fallback uses HTTP/1.1 on the same tunnel', {timeout: 4000}, async t => {
  const f = await viaProxy(t, 'http/1.1', (req, res) => {
    req.resume();
    res.end('fallback');
  });
  assert.deepEqual(await f.request(), {status: 200, data: 'fallback'});
});
test('client cancellation closes a paused HTTP/2 session and stops pings', {timeout: 4000}, async t => {
  let count = 0;
  let closed;
  const done = new Promise(resolve => { closed = resolve; });
  const f = await viaProxy(t, 'h2', stream => {
    count++;
    stream.resume();
    stream.session.once('close', closed);
    stream.respond({ ':status': 200 });
    stream.write('one');
  });
  const client = http.request({ host: '127.0.0.1', port: f.server.address().port,
    path: '/v1internal:streamGenerateContent', method: 'POST' });
  client.on('response', res => res.once('data', () => client.destroy()));
  client.end('test');
  await done;
  await pause(100);
  assert.match(f.logs.join(''), /client-closed .*bytes=3/);
  assert.equal(count, 1);
});
test('real HTTP truncation after flushed headers recovers without leaking stale headers', async t => {
  let count = 0;
  const upstream = http.createServer((req, res) => {
    req.resume();
    if (++count > 1) return res.end('ok');
    res.writeHead(200, { 'content-length': '100' });
    res.flushHeaders();
    setTimeout(() => res.destroy(), 20);
  });
  await new Promise(resolve => upstream.listen(0, '127.0.0.1', resolve));
  t.after(() => { upstream.closeAllConnections(); upstream.close(); });
  const f = await fixture(t, null, upstream);
  assert.deepEqual(await f.request(), { status: 200, data: 'ok' });
  assert.equal(count, 2);
  assert.match(f.logs.join(''), /status=200 bytes=0 .*code=ECONNRESET/);
});
test('200 reset before first byte is retried once despite duplicate errors', async t => {
  const f = await fixture(t, (req, respond, n) => {
    if (n > 1) return success(respond, 'recovered');
    interrupt(respond);
    req.emit('error', reset());
  });
  assert.deepEqual(await f.request(), { status: 200, data: 'recovered' });
  assert.equal(f.attempts.length, 2);
  assert.deepEqual(f.attempts[0].body, f.attempts[1].body);
  assert.match(f.logs.join(''), /upstream-error .*status=200 bytes=0 lastDataAt=none .*code=ECONNRESET/);
});
test('early closes and pre-header resets share one budget', async t => {
  const f = await fixture(t, (req, respond, n) => n === 1 ? req.emit('error', reset()) : interrupt(respond, null));
  assert.equal((await f.request()).status, 502);
  assert.equal(f.attempts.length, 3);
});
test('clean empty response and unrelated RPC are not retried', async t => {
  const f = await fixture(t, (_, respond, n) => n === 1 ? success(respond, '') : interrupt(respond));
  assert.deepEqual(await f.request(), { status: 200, data: '' });
  await assert.rejects(f.request('/v1internal:mutate?op=:streamGenerateContent'));
  assert.equal(f.attempts.length, 2);
});
test('committed generation is replayed identically after reset before headers', async t => {
  const f = await fixture(t, (req, respond, n) => n === 1 ? req.emit('error', reset()) : success(respond));
  assert.equal((await f.request()).status, 200);
  assert.equal(f.attempts.length, 2);
  assert.deepEqual(f.attempts[0].body, f.attempts[1].body);
});
test('persistent reset stops after three attempts and returns 502', async t => {
  const f = await fixture(t, req => req.emit('error', reset()));
  assert.equal((await f.request()).status, 502);
  assert.equal(f.attempts.length, 3);
});
test('unknown mutation and query-string lookalikes are not replayed', async t => {
  const f = await fixture(t, req => req.emit('error', reset()));
  for (const route of ['/v1internal:deleteModels', '/v1internal:mutate?op=generateContent', '/v1internal:onboardUser']) {
    assert.equal((await f.request(route)).status, 502);
  }
  assert.equal(f.attempts.length, 3);
});
test('upstream HTTP error is preserved without replay', async t => {
  const f = await fixture(t, (_req, respond) => success(respond, 'quota', 429));
  assert.deepEqual(await f.request(), { status: 429, data: 'quota' });
  assert.equal(f.attempts.length, 1);
});
test('a partial stream is terminated without replay or appended 502 text', async t => {
  const f = await fixture(t, (_req, respond) => {
    const res = new PassThrough();
    res.statusCode = 200;
    res.headers = {};
    respond(res);
    res.write('partial');
    setTimeout(() => res.destroy(reset()), 10);
  });
  await assert.rejects(f.request());
  await pause(80);
  assert.equal(f.attempts.length, 1);
  assert.match(f.logs.join(''), /upstream-error .*bytes=7 lastDataAt=\d{4}-.* idleMs=\d+/);
  assert.doesNotMatch(f.logs.join(''), /client-closed|partial/);
});
test('client cancellation during retry delay cancels pending replay', async t => {
  let client;
  const f = await fixture(t, req => {
    req.emit('error', reset());
    client.destroy();
  });
  client = http.request({ host: '127.0.0.1', port: f.server.address().port, path: '/v1internal:streamGenerateContent', method: 'POST' });
  client.on('error', () => {});
  client.end('test');
  await new Promise(resolve => client.once('close', resolve));
  await pause(100);
  assert.equal(f.attempts.length, 1);
});
