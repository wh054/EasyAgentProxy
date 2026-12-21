<div align="center">
  <img src="AppProxyHelper/Assets/EasyProxyAppIcon.png" width="96" alt="EasyProxy 图标">
  <h1>EasyProxy</h1>
  <p>为桌面 AI 应用和 Steam 网页生成独立的代理启动入口。</p>
  <p>
    <a href="https://github.com/wh054/EasyAgentProxy/releases">下载安装包</a> ·
    <a href="#快速开始">快速开始</a> ·
    <a href="#steam-网页代理">Steam 网页代理</a> ·
    <a href="https://github.com/wh054/EasyAgentProxy/issues">反馈问题</a>
  </p>
</div>

[![Windows regression tests](https://github.com/wh054/EasyAgentProxy/actions/workflows/windows-tests.yml/badge.svg)](https://github.com/wh054/EasyAgentProxy/actions/workflows/windows-tests.yml)
![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-blue)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)

EasyProxy 面向 Windows 用户，为 ChatGPT（含 Skydive 模式）、Cursor、Claude、Cindy、Antigravity 和 Steam 统一生成 `*-Proxy` 快捷方式。填写代理地址、勾选应用，即可从桌面或开始菜单使用新入口启动。

本仓库名为 **EasyAgentProxy**，应用及可执行文件名称为 **EasyProxy / EasyProxy.exe**。使用前需要准备可用的上游代理服务。

## 功能概览

- **应用自动发现**：识别常见安装目录及支持的 Microsoft Store/MSIX 桌面安装。
- **独立启动入口**：新增桌面和开始菜单快捷方式，保留原应用图标；通过 VBS 隐藏启动脚本窗口。
- **应用代理适配**：配置 Chromium 参数、代理环境变量，并同步支持的编辑器和后端设置。
- **Antigravity relay**：为部分不读取常规代理变量的请求提供本机转发及 language server 适配。
- **Steam 网页代理**：通过本地 HTTPS 反向代理处理商店、社区等网页，游戏下载和更新保留原网络链路。
- **CLI 右键菜单**：为 Claude Code、Codex CLI 添加“在此处打开”入口。
- **连接诊断**：检查端口、代理握手、CONNECT 和 TLS，提供动态日志。

桌面 AI 应用（Electron/Chromium）使用 `Environment` 模式，Steam 使用独立的网页反向代理流程，Skydive 原生进程（`Skydive.exe`）使用窄作用域的进程级 WinDivert 透明代理（TCP + SOCKS5 UDP，不修改系统 Hosts）。常规发行包默认不捆绑 WinDivert 驱动，首次使用 Skydive 代理时按需下载并校验 SHA-256。

## 支持的应用

| 应用 | `--app` 参数 | 默认快捷方式 | 专用适配 |
| --- | --- | --- | --- |
| ChatGPT Desktop | `chatgpt` | `ChatGPT-Proxy` | 动态解析 MSIX 安装目录、持久化 `.env`；检测到 Skydive 时启动弹出「1. 普通应用 / 2. Skydive 模式」选择（仅对 `Skydive.exe` 启用 WinDivert TCP + SOCKS5 UDP 透明代理） |
| Cursor | `cursor` | `Cursor-Proxy` | 合并编辑器代理设置 |
| Claude Desktop | `claude` | `Claude-Proxy` | HTTP 兼容代理、MSIX 启动回退及 Cowork 服务检查 |
| Cindy | `cindy` | `Cindy-Proxy` | HTTP 兼容代理、无代理后台实例自动重启 |
| Antigravity | `antigravity` | `Antigravity-Proxy` | CloudCode relay 与 language server shim |
| Antigravity IDE | `antigravity-ide` | `Antigravity IDE-Proxy` | CloudCode relay 与 language server 旁路副本 |
| Steam（网页） | `steam` | `Steam-Proxy` | 网页域名白名单、Hosts 与证书生命周期管理 |
| 其他 Electron/Chromium 应用 | `--target` 指定 exe | `<名称>-Proxy` | 通用启动参数与环境变量，兼容性取决于目标应用 |

`codex` 是 `chatgpt` 的兼容别名。本项目对 ChatGPT 使用 `OpenAI.Codex` 包标识，优先寻找 `ChatGPT.exe`，兼容旧版 `Codex.exe`。桌面应用的 PATH 回退会检查 Electron `resources` 目录，避免将同名 CLI 当作桌面应用。

## 快速开始

1. 从 [GitHub Releases](https://github.com/wh054/EasyAgentProxy/releases) 下载发布资产；使用安装器安装，或在单文件发布目录中运行 `EasyProxy.exe`。
2. 打开 EasyProxy，填写代理地址，例如 `http://127.0.0.1:7890` 或 `socks5://127.0.0.1:7890`。
3. 点击“检查代理”，确认代理服务可用。
4. 勾选目标应用，点击“一键生成代理启动脚本”。Steam 也在同一列表中。
5. 从桌面或开始菜单运行新生成的 `*-Proxy` 快捷方式。

应用更新、安装路径变化或代理地址修改后，重新生成对应入口。排查代理未生效时，先完全退出目标应用，再通过新入口启动。

> 本机 SOCKS 地址会被部分后端转换为同地址、同端口的 HTTP 兼容形式。例如 `socks5://127.0.0.1:7890` 对部分组件会变为 `http://127.0.0.1:7890`。该端口需要同时支持 HTTP 和 SOCKS；只有 HTTP 的端口请直接填写 `http://`。

### 命令行生成入口

以下 PowerShell 示例在 `EasyProxy.exe` 所在目录执行：

```powershell
# 为所有已检测到的应用生成入口
.\EasyProxy.exe scripts --app all --proxy http://127.0.0.1:7890

# 只为指定应用生成入口；--app 可替换为上表中的值
.\EasyProxy.exe scripts --app chatgpt --proxy socks5://127.0.0.1:7890
.\EasyProxy.exe scripts --app steam --proxy socks5://127.0.0.1:7890

# 在默认的已安装应用生成流程中，额外加入指定 exe
.\EasyProxy.exe scripts --target "C:\Path\To\App.exe" --name "My App" `
  --proxy http://127.0.0.1:7890
```

使用 `--out DIR` 或 `--output DIR` 可以指定脚本输出目录。`scripts` 默认使用 `--app all`；`--target` 会额外加入指定程序。

默认情况下，脚本保存在目标应用目录的 `EasyProxy` 子目录。支持的 WindowsApps/MSIX 应用使用对应包的可写 `LocalCache\EasyProxy`；目标目录不可写时回退到 `%LOCALAPPDATA%\EasyProxy` 下。Steam 的回退目录是 `%LOCALAPPDATA%\EasyProxy\Steam`。

## 应用代理如何工作

```text
桌面 / 开始菜单中的 应用名-Proxy.lnk
  → 隐藏窗口的 .vbs
  → 设置代理参数及环境变量的 .cmd
  → 应用专用准备流程
  → 目标 exe / MSIX 激活入口
```

通用代理地址支持 `http://`、`https://`、`socks://`、`socks5://`。启动器会规范化 `--disable-quic`、`--proxy-server`、`--proxy-bypass-list`，并按应用适配注入 `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY`、gRPC 变量及其小写形式，以及本机地址的绕过列表。

| 应用 | 配置与启动行为 |
| --- | --- |
| ChatGPT | 将后端代理变量合并到 `%CODEX_HOME%\.env`；未设置 `CODEX_HOME` 时使用 `%USERPROFILE%\.codex\.env`，保留其他配置 |
| Cursor | 合并 `%APPDATA%\Cursor\User\settings.json` 中的代理及 language server 环境设置 |
| Claude | 使用 HTTP 兼容代理，并合并 `%USERPROFILE%\.claude\settings.json` 的 `env`；启动时按需尝试启动已有的 `CoworkVMService` |
| Cindy | 使用 HTTP 兼容代理参数与环境变量，脚本写入 `%LOCALAPPDATA%\EasyProxy\Cindy`；若检测到未挂代理的后台单例进程会先重启再拉起 |
| Antigravity 系列 | 同步编辑器设置，并准备本机 relay 和对应的 language server 适配 |

ChatGPT、Claude 的 MSIX 路径从当前用户的 AppX 注册表项读取，并按版本号选择最新包，失败时回退到 WindowsApps 目录枚举。启动时再次解析路径，先尝试直接运行，失败后通过包激活启动；此流程避免依赖可能阻塞的 `Get-AppxPackage` 查询。

代理脚本会写入上述应用设置及 `.env`。这些是持久的用户配置，也可能影响从其他入口启动的相关组件；删除快捷方式不会自动撤销这些设置。

### Skydive（集成于 ChatGPT-Proxy）

检测到 ChatGPT 安装目录中的 `resources\skydive\Skydive.exe` 后，Skydive 代理直接集成在统一的 **`ChatGPT-Proxy`** 桌面入口中，不再产生重复的 `Skydive-Proxy` 快捷方式。双击 `ChatGPT-Proxy` 时会弹出模式选择窗口（支持键盘数字键 `1` / `2` 快速选择）：

1. **1. 普通应用**：常规 `Environment` 模式启动 ChatGPT 并同步 `%CODEX_HOME%\.env`，**免管理员权限**。
2. **2. Skydive 模式**：先开启仅针对 `Skydive.exe` 的进程级 WinDivert 透明代理（带系统托盘图标，同上游自动复用不重复弹 UAC），再启动带代理的 ChatGPT；当 ChatGPT 与 Skydive 全部退出后自动停止并释放驱动，也可随时右键托盘图标手动停止。

命令行也支持通过 `--mode normal` 或 `--mode skydive` 跳过选择弹窗直接启动（如 `EasyProxy launch --app chatgpt --mode skydive`）。

**为什么使用窄作用域 WinDivert 透明代理**：Windows 版 `Skydive.exe` 是带 `uiAccess="true"` 的 Swift + WinUI 3 原生程序，由 `ChatGPT.exe` 经 MSIX 执行别名拉起，不会继承父进程代理环境变量；同时其语音、实时画面与操控通道运行在内置 WebRTC 引擎（`SkydiveRTC.dll`）上，直接连接动态远端 IP 与 UDP 端口。

- **严格进程隔离，不改 Hosts**：仅按进程名及路径匹配 `resources\skydive\Skydive.exe`（不跟踪 `codex.exe` 子进程，也不影响 `ChatGPT.exe`、浏览器或系统其他软件），**不修改 Windows Hosts**，无需安装 CA 证书。
- **全协议覆盖（TCP + WebRTC UDP）**：
  - TCP 连接自动做 TLS SNI 嗅探，经上游代理远端解析域名，支持完整 `ClientHello` 首包失败自动重试；
  - 上游使用 `socks5://` 时自动启用 **按本地端口复用的 SOCKS5 `UDP ASSOCIATE`**（Direct WinDivert 注入），覆盖 WebRTC STUN/ICE/DTLS/SRTP/SCTP 与 Full-Cone 回包；
  - 自动阻断 `Skydive.exe` 的非回环 IPv6 出站，使其回落到被代理的 IPv4，防止旁路。
- **按需驱动缓存与安全租约**：主程序单文件发布默认不包含 WinDivert 驱动；首次启用 Skydive 代理时优先复用系统/目录已有驱动，缺失时自动下载官方 WinDivert 2.2.2 到 `%LOCALAPPDATA%\EasyProxy\WinDivert\<arch>` 并校验 SHA-256。启动时请求一次 UAC 提权，提权助手通过用户隔离的命名管道租约跟踪启动器，退出或异常终止时自动释放 WinDivert 句柄。
- **上游协议要求**：Skydive 语音与实时视频依赖 WebRTC UDP，**强烈建议使用支持 UDP 的 `socks5://` 代理**（例如本地混合端口 `socks5://127.0.0.1:7890`）。填写 `http://` 时仅代理 TCP，无法转发 UDP。

如需排查或手动启停 Skydive 透明代理，可在 GUI 首页右键 `ChatGPT 应用`，或执行以下命令：

```powershell
# 无需提权，检查驱动、连续 TLS 稳定性与 SOCKS5 UDP ASSOCIATE
.\EasyProxy.exe skydive check --proxy socks5://127.0.0.1:7890

# 手动启动/查看/停止 Skydive 进程级透明代理（省略 --proxy 时使用已保存配置）
.\EasyProxy.exe skydive start --tray
.\EasyProxy.exe skydive status
.\EasyProxy.exe skydive stop
```

日志位于 `%LOCALAPPDATA%\EasyProxy\logs`。

### Antigravity relay

```text
Antigravity / Antigravity IDE
  → language server shim / patched 副本
  → http://127.0.0.1:18990
  → 配置的上游代理
```

- 两个应用可以复用同一个健康 relay，脚本与日志位于 `%LOCALAPPDATA%\EasyProxy\AntigravityRelay`。
- 运行依赖本机 Node.js；缺失时会尝试通过 `winget` 安装 Node.js LTS。没有 `winget` 时需手动安装。
- relay 使用从 Node.js 复制的专用运行程序 `EasyProxyRelayHost.exe`，运行目录按 Node.js 文件哈希区分。
- 流式生成请求通过现有代理隧道优先协商 HTTP/2。等待响应或数据暂停期间，每 8 秒发送一个 HTTP/2 PING 保活，收到正文后重新计时。PING 不写入模型输出。查看日志中的 `protocol=h2` 和 `pingAcks` 可确认协议和保活应答次数。上游只支持 HTTP/1.1 时仍可转发，但没有 HTTP/2 保活。若需排查兼容性，可在启动 relay 前设置 `EASYPROXY_STREAM_HTTP2=0`。
- 对已识别的 `streamGenerateContent` POST，收到上游 200 后等到首个非空数据块再发送响应头。首字节前连接重置可重试，与响应头前的重试共用默认 3 次尝试。上游仍可能对中断的请求计费。已输出任何数据后不会重放。
- 断流日志按请求编号记录 `upstream-error`、`relay-timeout` 或 `client-closed`，以及每次尝试的响应字节数、最后收包时间（UTC）、空闲时长和错误码。上游错误只能说明 Relay 观察到的连接方向，不能直接判定哪个代理节点断开。
- Antigravity 会备份原始 language server 并安装 shim；Antigravity IDE 使用 `.easyproxy-pristine.exe` / `.easyproxy-patched.exe` 旁路副本，通过设置指向 patched 副本。
- 应用升级后如适配被覆盖，重新生成代理入口。

### Claude / Codex CLI 右键菜单

在 GUI 中点击“CLI 右键菜单...”，可安装或卸载资源管理器目录右键入口“在此处打开 Claude”和“在此处打开 Codex”。需要对应 CLI 命令已加入 `PATH`。

脚本位于 `%LOCALAPPDATA%\EasyProxy\CliContextMenu`。启动时优先使用 Windows Terminal，缺失时回退到 PowerShell，并以选中的目录作为工作目录。

## Steam 网页代理

Steam 使用 Hosts 接入的本地 HTTPS 反向代理。通过 `Steam-Proxy` 启动时，后台就绪后才启动 Steam；配置的上游仅用于网页白名单，不向 Steam 注入通用代理环境变量，也不设置系统代理。

```text
Steam / 浏览器对白名单域名的请求
  → EasyProxy 管理的 Hosts 映射
  → 127.0.0.1:80 / 127.0.0.1:443
  → HTTP(S) / SOCKS5 上游代理，或独立 DNS 解析后直连
  → Steam 网页服务
```

### 代理范围

当前白名单包含 12 个明确域名，不使用 Steam 或 CDN 后缀通配：

| 网页分组 | 域名 |
| --- | --- |
| 商店、帮助、登录、结算 | `store.steampowered.com`、`help.steampowered.com`、`login.steampowered.com`、`checkout.steampowered.com` |
| 社区 | `steamcommunity.com`、`www.steamcommunity.com` |
| 图片及静态资源 | `steamuserimages-a.akamaihd.net`、`community.akamai.steamstatic.com`、`avatars.akamai.steamstatic.com`、`store.akamai.steamstatic.com`、`community.steamstatic.com` |
| 社区视频封面 | `img.youtube.com` |

游戏下载、更新、SteamPipe、UDP 和游戏联机保留原链路。`media.steampowered.com`、`steamcdn-a.akamaihd.net`、`cdn.akamai.steamstatic.com`、`api.steampowered.com` 不写入 Hosts；网页转发还会拦截 depot 下载路径。

### 权限、证书与退出恢复

- **生成入口时**只创建脚本和快捷方式。运行 `Steam-Proxy` 时才首次安装或复用 EasyProxy 的当前用户 CA，并通过 UAC 启动后台、写入专用 Hosts 标记区。
- **需要空闲的 TCP 80 / 443 端口**。与 Watt Toolkit 等使用同端口的工具同时运行会产生冲突；UAC 提权需要使用同一 Windows 用户。
- **Hosts 映射作用于系统域名解析**。会话期间，浏览器等其他程序访问上述域名也可能经过本地代理。
- **同一安装路径的 Steam 主进程全部退出后**，后台自动停止、Hosts 恢复、临时会话配置删除。关闭 EasyProxy 主窗口不会结束正在运行的 Steam 代理会话。
- **CA 信任及私钥保留供下次复用**。临时会话配置和 CA 私钥使用当前用户 DPAPI 加密；停止代理不会移除 CA 信任。

Steam 数据与日志位于 `%LOCALAPPDATA%\EasyProxy\SteamProxy`。更新或卸载 EasyProxy 前先退出 Steam 代理会话，或执行 `steam stop`。如需移除 CA 信任，再执行 `steam remove-cert`。

### 手动管理命令

```powershell
# 查看后台、CA 信任、Hosts 和日志位置
.\EasyProxy.exe steam status

# 手动启动后台；不启动 Steam，需自行停止
.\EasyProxy.exe steam start --proxy socks5://127.0.0.1:7890

# 或通过独立 DNS 解析后直连回源
.\EasyProxy.exe steam start --direct

# 停止后台并恢复 EasyProxy 管理的 Hosts 映射
.\EasyProxy.exe steam stop

# 可单独安装 CA 信任；移除前必须先停止代理
.\EasyProxy.exe steam install-cert
.\EasyProxy.exe steam remove-cert
```

`Steam-Proxy` 使用生成入口时选择的代理地址作为临时会话参数。`steam start` 是手动维护模式，不随 Steam 退出而停止；省略 `--proxy` / `--direct` 时沿用已保存的配置，切换上游前应先停止后台。异常退出留下映射时，可再次执行 `steam stop` 恢复。

此功能使用 .NET 10 Kestrel 与 YARP，支持流式 HTTP、WebSocket、动态叶子证书及上游 TLS 信任链校验；直连使用独立 DoH 查询 IPv4 地址。日志不记录请求路径、Cookie 或认证头。当前实现不包含远程规则订阅、伪装 SNI、HTML 注入或第三方修复脚本，访问效果取决于网络、上游代理及客户端证书策略。

## JSON 配置模式

需要直接诊断或启动指定程序时，可使用 [示例配置](app-proxy.example.json)：

```powershell
.\EasyProxy.exe init --config app-proxy.json
# 编辑配置中的 targetPath 和 proxyUri 后执行：
.\EasyProxy.exe check --config app-proxy.json
.\EasyProxy.exe run --config app-proxy.json
.\EasyProxy.exe ui --config app-proxy.json
```

主要字段包括 `targetPath`、`targetArguments`、`workingDirectory`、`proxyUri`、`injectProxyEnvironment`、`noProxy`、`waitForExit` 和 `diagnostics`。`mode` 只支持 `Environment`；`runDiagnosticsBeforeLaunch` 与 `abortLaunchWhenDiagnosticsFail` 控制启动前检查及失败后的行为。

相对日志路径以配置文件所在目录解析，默认日志目录为 `logs`。完整字段以示例配置为准。

## 常见问题

| 问题 | 排查方法 |
| --- | --- |
| 启动后代理未生效 | 确认使用 `*-Proxy`；完全退出应用后重试，并确认端口支持填写的代理协议 |
| 检测不到应用 | 确认已安装，或用 `--target` 指定桌面 exe；不要选择同名 CLI 可执行文件 |
| 应用更新后入口失效或图标异常 | 重新生成入口，更新脚本与快捷方式 |
| 代理检查失败 | 确认代理进程监听正常，再查看 GUI 日志中的握手、CONNECT 或 TLS 错误 |
| Antigravity relay 无法启动 | 检查 Node.js、`127.0.0.1:18990` 占用及 relay 目录中的日志 |
| Steam 网页无法打开 | 检查 80 / 443 占用、同用户提权和 CA 信任；用 `steam status` 查看状态 |
| Steam 停止后网页仍异常 | 执行 `steam stop` 恢复残留 Hosts 映射，再检查状态 |
| 严格证书撤销检查失败 | 当前本地 CA 未提供 CRL；Windows curl 可能报告 `CRYPT_E_NO_REVOCATION_CHECK`，不同客户端需分别验证 |
| CLI 右键菜单不出现 | 确认 CLI 已加入 `PATH`，在 GUI 中卸载后重新安装菜单 |

提交 [Issue](https://github.com/wh054/EasyAgentProxy/issues) 时，请提供 EasyProxy 版本、目标应用版本、安装方式、复现步骤和脱敏日志，移除代理凭据、Cookie、令牌、证书私钥及个人配置。

## 从源码构建

开发环境：Windows 10/11、.NET 10 SDK。运行 relay 测试还需要 Node.js（[Windows CI](.github/workflows/windows-tests.yml) 使用 Node.js 22）。自包含发布的主程序无需另装 .NET 运行时；Antigravity relay 仍依赖 Node.js。

以下命令在仓库根目录执行，假设 `dotnet` 已加入 `PATH`；也可替换为 `.\.dotnet\dotnet.exe`。

```powershell
# 编译主程序
dotnet build .\AppProxyHelper\AppProxyHelper.csproj -c Release

# 运行 C# 回归测试；项目使用自定义测试入口
dotnet run --project .\AppProxyHelper.Tests\AppProxyHelper.Tests.csproj -c Release

# 运行 relay 回归测试
node --test .\scripts\antigravity-relay.test.cjs

# 发布 win-x64 自包含单文件程序
.\build-exe.bat win-x64 Release
```

单文件发布输出到 `dist\EasyProxy-win-x64`，包含主程序和示例配置，不包含 WinDivert 驱动。

需要安装包时，可运行：

```powershell
# NSIS EXE 安装器
.\build-setup.bat patch

# WiX MSI 安装包
.\build-msi.bat patch
```

构建脚本优先使用仓库内的 `.dotnet\dotnet.exe`，否则使用 `PATH` 中的 `dotnet`。安装包版本由 `installer\version.txt` 管理；`patch`、`minor`、`major` 控制版本推进，成功后才更新版本文件。工具准备及版本规则见 [安装包说明](installer/README.md)。

## 项目结构

```text
AppProxyHelper/          WinForms 主程序、代理启动器与 Steam 反向代理
AppProxyHelper.Tests/    C# 回归测试与本地协议测试
scripts/                Antigravity relay、Node.js 测试及构建辅助脚本
installer/              NSIS / WiX 安装定义与版本文件
.github/workflows/      Windows CI
app-proxy.example.json  Environment 模式配置示例
PROJECT_DESCRIPTION.md  设计、应用适配及维护约束
build-exe.bat           自包含单文件发布
build-setup.bat         NSIS 安装器构建
build-msi.bat           MSI 构建
```

实现细节与维护约束见 [项目设计说明](PROJECT_DESCRIPTION.md)。
