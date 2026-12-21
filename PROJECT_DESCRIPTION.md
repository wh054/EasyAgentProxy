# EasyProxy 项目说明

EasyProxy 为 Electron/Chromium 桌面 AI 应用和 Steam 提供统一的代理启动入口。应用在同一列表勾选并一键生成 `应用名-Proxy` 快捷方式；Steam 的启动入口负责先准备本地网页反向代理，再启动客户端。所选上游仅用于 Steam 网页，游戏下载和更新保持原链路。

## 产品方向

早期 Transparent 方案依赖 WinDivert 做系统级透明拦截。实际验证中，ChatGPT 和 Antigravity 在关闭全局 TUN 后会遇到首包慢、重连、QUIC/UDP 绕行、WinDivert 驱动兼容等问题。对当前目标应用来说，Transparent 没有比显式 Chromium 代理参数和环境变量更稳定。

现在产品入口收敛为：

1. Electron/Chromium 应用固定使用 `Environment` 方案；Steam 使用自己的 HTTPS 反向代理。
2. 桌面与开始菜单生成瘦 `应用名-Proxy.lnk` 快捷方式，直接指向 `EasyProxy.exe launch --app <id>`（不覆盖原应用图标）。
3. 启动阶段动态查找目标最新版 exe、注入 Chromium 参数与代理环境变量、同步 VS Code 风格 settings、按内容指纹自愈 Antigravity shim/IDE 补丁与 CloudCode relay；Steam 入口等待后台代理就绪后启动客户端。
4. 代理地址保存在 `%LOCALAPPDATA%\EasyProxy\launcher-settings.json` 与配置文件中，图标缓存在 `%LOCALAPPDATA%\EasyProxy\Icons\`，**目标应用更新或修改代理地址后均无需重新生成快捷方式**。
5. 不再往目标应用安装目录写入 `.cmd` / `.vbs` / `.ps1` 脚本。

Steam 纳入首页应用勾选及 `scripts --app steam` / `scripts --app all` 的既有生成流程。其后台服务负责 Hosts 接入、本地 HTTPS 终结、可选上游代理及独立 DNS 回源，不改变 `AppProxyConfig.mode`。生成 Steam 快捷方式不会修改 Hosts 或根证书信任；运行 `Steam-Proxy` 时首次安装当前用户 CA，后续复用并保留。Steam 主进程退出后停止后台、恢复 Hosts 并删除临时会话配置。

## 应用处理策略

### ChatGPT

ChatGPT 使用 Chromium 参数、环境变量和 `CODEX_HOME\.env` 代理配置。快捷方式通过 `EasyProxy.exe launch --app chatgpt` 启动：

ChatGPT 的 Microsoft Store 包仍使用技术包名 `OpenAI.Codex`，目录会在每次更新后带上新的版本号，例如：

```text
C:\Program Files\WindowsApps\OpenAI.Codex_26.519.2736.0_x64__2p2nqsd0c76g0
```

因此不能在快捷方式中硬编码完整版本路径。启动阶段在 `AppProxyLauncher` 中直接查询当前用户的 AppX 注册表 `PackageRootFolder`（并按版本号倒序选择最新包），不使用 `Get-AppxPackage`（Store 更新后该 cmdlet 可能阻塞）。若注册表查询不可用，再回退枚举 `C:\Program Files\WindowsApps\OpenAI.Codex_*__2p2nqsd0c76g0`。`ShortcutIconCache` 会将主程序图标缓存至 `%LOCALAPPDATA%\EasyProxy\Icons\chatgpt.ico`，避免旧版本目录被移除后快捷方式图标变白；若直接启动 WindowsApps exe 被拒，则通过原生 COM `IApplicationActivationManager` 在 STA 线程激活包。

生成入口为 `ChatGPT-Proxy.lnk`。

### Skydive（集成于 ChatGPT-Proxy）

Windows 版 Skydive 与 ChatGPT 共用 `OpenAI.Codex` 包和主程序（存在 `resources\skydive\Skydive.exe` 时自动识别）。桌面入口统一收敛到 `ChatGPT-Proxy.lnk`（`EasyProxy.exe launch --app chatgpt`），生成 `ChatGPT-Proxy.lnk` 时自动清理旧版 `Skydive-Proxy.lnk`；双击启动时弹出 `ChatGptLaunchModeDialog` 让用户明确选择：

- **1. 普通应用**：走常规 `Environment` 模式与 `CODEX_HOME\.env`，免 UAC 提权；
- **2. Skydive 模式**：先开启仅针对 `Skydive.exe` 的进程级 WinDivert 透明代理（系统托盘常驻、同上游自动复用、上游变更自动切换），再启动带代理的 ChatGPT；会话随 ChatGPT 与 Skydive 全部退出（35s 更新重启宽限）自动回收，也可右键托盘图标随时手动停止。

命令行提供 `--mode ask|normal|skydive`（`watch-chatgpt` 自动更新接管直接调用 `LaunchWithResultAsync` 不弹窗），并兼容保留 `EasyProxy skydive start|check|status|stop` 与 `EasyProxy launch --app skydive`。GUI 首页右键 `ChatGPT 应用` 可直接查看状态、诊断（TLS + UDP）或手动启停 Skydive 透明代理。

静态分析与实机验证确认：`Skydive.exe` 是声明 `uiAccess="true"` 的 Swift + WinUI 3 原生程序，由 `ChatGPT.exe` 通过 `windows-account.node` 调用 `ShellExecuteExW` 拉起 MSIX 别名 `openai-skydive-taskbar.exe`，不继承父进程代理环境变量；其 HTTPS 控制/信令面使用 `FoundationNetworking.dll`（内嵌 `libcurl` + Schannel，访问 `chatgpt.com`、`ab.chatgpt.com` 及 Statsig `skydive_tc_destination` 下发地址），核心实时视频/语音/操控 DataChannel 使用 `SkydiveRTC.dll`（Google `libwebrtc` + BoringSSL，无内置代理客户端，直接向动态远端 IP 与 UDP 端口收发），子进程 `codex.exe` 读取 `%CODEX_HOME%\.env`。

#### 2026-12-21 Windows 实测与方案切换

- 早期 Hosts + 3 域名 TCP 443 透传方案实测：仅 `chatgpt.com`、`ab.chatgpt.com` 的 HTTPS 经 SOCKS5 转发，`Skydive.exe` 未访问 `api.openai.com`（该字符串仅为 JWT claims 键名）；语音任务显示 `Couldn't connect to Skydive`（绑定 6 个本地 UDP 端口），同时上游代理自身存在坏节点导致的 ~5.4s TLS 握手 EOF；独立测试确认上游支持 SOCKS5 `UDP ASSOCIATE`。
- 因此将 Skydive 正式切换为 **窄作用域进程级 WinDivert 透明代理**（不修改系统 Hosts，不引入 CA 证书，也不恢复面向 Electron 应用的全局透明模式）：
  1. **严格隔离作用域**：仅按进程名及路径后缀 `resources\skydive\Skydive.exe` 匹配 `Skydive.exe`，`TrackChildProcesses = false`（`ChatGPT.exe` 保持 `Environment` 模式，`codex.exe` 沿用 `%CODEX_HOME%\.env`），且排除 EasyProxy 自身 PID。
  2. **TCP + TLS SNI + 首包重试**：`TransparentTcpProxyServer` 使用临时空闲端口（`RedirectListenPort = 0`）、对 443/5349/8443 做 TLS SNI 嗅探，并对完整单记录 `ClientHello` 在未收到上游首字节前做最多 2 次自动重试，抵御多节点代理池中失效节点导致的 5s EOF。
  3. **WebRTC UDP 转发**：关闭 `BlockQuicUdp443`；当上游为 `socks5://` 时启用改造后的 `TransparentUdpProxyServer`——按本地 `LocalPort` 复用同一条 SOCKS5 `UDP ASSOCIATE`，在 WinDivert 捕获出站 UDP 后直接丢弃原包并通过 `SendOnly` 句柄构造完整 IPv4+UDP 包注入入站回包，保留 Cone NAT 映射与 Full-Cone 远端源地址，覆盖 STUN/ICE/DTLS/SRTP/SCTP；旁路回环、RFC1918 私网、链路本地、多播与广播地址。
  4. **IPv6 防旁路**：对命中 `Skydive.exe` 的非回环 IPv6 出站在 `Socket` (`CONNECT`) 与 `Network` 层直接阻断，迫使 `libcurl` 与 `libwebrtc` 回落到被代理的 IPv4。
  5. **按需驱动与命名管道租约**：`SkydiveSession` 在常规无驱动发行包基础上按需检查或下载校验 SHA-256 后的 WinDivert 2.2.2 至 `%LOCALAPPDATA%\EasyProxy\WinDivert\<arch>`；通过用户 SID 隔离的命名管道传递代理配置（避免命令行泄露凭据）并维持租约，启动器退出或崩溃时提权助手自动释放 WinDivert 句柄。
  6. **第三方 WFP 防火墙兼容与 TCP 挥手宽限**：实机排查发现火绒 6.0 网络防护 WFP 驱动（`hrwfpdrv.sys`）会对带载荷的 TCP 数据包（`ClientHello`/`ServerHello`）重注入，使 WinDivert 将其标为 `Impostor=1`，因此网络层过滤器不排除 `impostor`（未改写透传包保持原始 `Impostor` 以保留 TTL 防环路保护）；同时为 `Win32Error=1450` 提供安全软件漏洞驱动拦截（BYOVD）说明，并在 TCP 连接释放后保留 5 秒挥手宽限映射以完整转发 `FIN`/`ACK`。
  7. **诊断与实机验证**：`skydive check` 免提权执行驱动检查、每域名 3 次连续 TLS 稳定性探测及 SOCKS5 `UDP ASSOCIATE` DNS 实测；2026-12-21 Windows 实机验证确认 `ab.chatgpt.com`、`chatgpt.com`、Azure WebRTC TURN TCP 与共享 SOCKS5 UDP 转发（单端口复用 4 个远端节点收发数千包、逾 2 MB 实时流）全部贯通，Skydive 语音与操控可用且 Hosts 零改动。

### Cursor

Cursor 使用 Chromium 参数、环境变量（含 `NODE_USE_ENV_PROXY=1`）和用户 settings 注入。

生成入口为 `Cursor-Proxy.lnk`。

### Cindy

Cindy 使用 HTTP 兼容的 Chromium 代理参数与 `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` 环境变量，使内置 `codex-proxy`、`anthropic-compat-proxy`、`outbound-fetch` 以及派生的 Codex/Claude Code/Pi 子进程统一走代理并豁免本机回环。启动前 `AppProxyLauncher` 原生检测是否存在未带 `--proxy-server=` 的 `Cindy.exe` 驻留实例，若有则先结束旧实例再启动。生成入口为 `Cindy-Proxy.lnk`。

### Antigravity

新版 Antigravity 除了 Chromium 参数和环境变量，还需要 CloudCode relay 与 language server shim。

链路：

```text
Antigravity-Proxy.lnk
  -> EasyProxy.exe launch --app antigravity
  -> 自愈检查 resources\bin\language_server.exe 指纹（若被更新覆盖则刷新备份并重装 shim）
  -> 确保 127.0.0.1:18990 Node CloudCode relay（代理地址变更时自动重启）
  -> Antigravity.exe
  -> EasyProxy language_server.exe shim
  -> language_server.easyproxy-original.exe
```

shim 会把 CloudCode endpoint 改到本机 relay，relay 再通过用户代理访问 Google CloudCode/Google APIs。relay 保留脱敏日志 `Antigravity CloudCode Relay.log`，用于排查请求是否到达上游、耗时和 HTTP 状态。relay 脚本和日志位于 `%LOCALAPPDATA%\EasyProxy\AntigravityRelay`，避免 Antigravity 更新时锁住安装目录。启动阶段的 `v1internal:onboardUser` 偶尔会因为上游响应超过 Antigravity 的短超时而失败，relay 会对该接口做备用 upstream 重试和短期缓存。

如果 Antigravity 更新覆盖了 `language_server.exe`，下一次通过快捷方式启动时 `AntigravityLanguageServerShim` 会按文件哈希与版本信息自动识别新版二进制、刷新 `pristine` 备份并重装 shim，无需手动重新生成入口。

### Antigravity IDE

Antigravity IDE 的 language server 位于：

```text
resources\app\extensions\antigravity\bin\language_server_windows_x64.exe
```

实测该 server 对普通 `HTTP_PROXY`/`HTTPS_PROXY` 环境变量不稳定。当前策略按原始二进制 SHA-256 在本地缓存目录生成 patched 副本，**不向 IDE 安装目录写入任何额外文件**：

```text
%LOCALAPPDATA%\EasyProxy\AntigravityIDE\cache\<sha256>-v1\language_server_windows_x64.easyproxy-patched.exe
```

链路：

```text
Antigravity IDE-Proxy.lnk
  -> EasyProxy.exe launch --app antigravity-ide
  -> 检查 language_server_windows_x64.exe 文件长度/时间/哈希（命中缓存秒过，IDE 更新后自动生成新副本）
  -> 同步 settings.json 中的 codeiumDev.languageServerBinaryPath 等代理项
  -> 确保 127.0.0.1:18990 Node CloudCode relay
  -> Antigravity IDE.exe
  -> 缓存的 patched language server
```

settings 写入：

- `jetski.cloudCodeUrl = http://127.0.0.1:18990`
- `codeiumDev.languageServerBinaryPath`
- `codeiumDev.machineLanguageServerBinaryPath`
- `codeiumDev.languageServerEnv`
- `http.proxy` 等基础代理项

patched 副本会把 CloudCode、OAuth userinfo/tokeninfo、Drive/Upload 相关硬编码请求导向本机 relay。Antigravity 与 Antigravity IDE 可同时运行，并复用同一个健康的 `127.0.0.1:18990` relay。

### Steam 网页代理

实现依据为 `docs/Watt Toolkit Steam 加速实现分析报告.md` 的网页分组。本版本接管商店、社区、帮助、登录、结算、专用图片/静态资源及视频封面，共 12 个明确域名；域名清单见 README 的“Steam 网页代理”。不使用 Steam 或 CDN 后缀通配。

从原 16 域规则中排除 `media.steampowered.com`（更新组）、`steamcdn-a.akamaihd.net` / `cdn.akamai.steamstatic.com`（通用共享 CDN）和 `api.steampowered.com`（包含下载服务器发现）。游戏下载、更新、SteamPipe 与独立 CDN 修复域名不写 Hosts；原有下载链路保持不变。Steam 启动入口不注入通用代理环境变量或设置系统代理，配置的上游仅用于网页白名单。

```text
首页应用列表勾选 Steam（网页） → 一键生成代理快捷方式
  -> Steam-Proxy.lnk
  -> EasyProxy.exe launch --app steam
  -> EasyProxy steam launch（动态读取当前配置中的代理地址）
  -> 首次安装或复用当前用户 EasyProxy Steam CA 信任
  -> 隐藏、提权的 EasyProxy steam run-session 后台进程
  -> 127.0.0.1:80（HTTPS 跳转） / 127.0.0.1:443（SNI 动态证书）
  -> 专用 Hosts 标记区
  -> 启动 Steam；仅白名单网页经用户上游代理或独立 DNS 直连回源
  -> 游戏下载、更新和下载服务发现沿原链路
  -> 等待同路径 Steam.exe 主进程全部退出（重启宽限约 4 秒）
  -> 结束本次后台，恢复 Hosts，删除临时会话配置；保留 CA 供下次使用
```

Steam 与其他应用共用首页代理地址、应用勾选列表和生成按钮，勾选项显示“Steam（网页）”，提示游戏下载和更新沿原链路，不新增页面或布局。生成入口为桌面/开始菜单中的 `Steam-Proxy.lnk`。快捷方式调用 `launch --app steam`，再由 `steam launch` 为本次会话准备后台服务，等待就绪后启动 Steam。首次安装或复用 CA、通过同用户 UAC 写 Hosts 均在运行阶段处理，不在生成阶段执行。关闭 GUI 不影响当前 Steam 会话。

`SteamProcessLifetime` 以 Steam.exe 完整路径跟踪主进程：兼容 Steam 已运行、启动器瞬退、单例传参和短暂更新重启，忽略其他安装路径的 Steam 及 `steamwebhelper.exe`。全部主进程连续约 4 秒不存在后，会话停止后台、恢复 Hosts 并删除临时配置；已安装 CA、证书私钥和信任保留供下次复用，原有配置、诊断日志、快捷方式保留，不终止 Steam 进程。

CLI 保留 `steam start [--proxy URI | --direct]`、`steam stop`、`steam status`、`steam install-cert`、`steam remove-cert`；快捷方式入口消费 `launch --app steam`（进而调用 `steam launch`），`steam run-session`、`steam run` 和 `steam recover` 用于内部会话、手动后台与异常恢复。`steam launch` 的上游地址仅用于本次会话，不写成长期 Steam 设置。直接使用 `steam start` 则属于独立的手动维护模式，不会启动客户端，也不随客户端退出而停止；无参数时沿用已保存的 Steam 上游配置，首次默认值与其他应用的代理默认值一致。

后台服务监听成功后才写 Hosts；停止或启动失败时恢复 EasyProxy 自己管理的映射。默认数据目录为 `%LOCALAPPDATA%\EasyProxy\SteamProxy`。会话设置使用临时的 `session-settings.dat`，退出后删除，不改永久的 `settings.dat`。会话与手动维护模式复用 EasyProxy 自己的 CA，证书私钥以当前用户 DPAPI 加密并持久保存，当前用户根证书信任不随会话退出而移除，也不复用 Watt Toolkit 私钥。用户需要移除信任时，在停止代理后手动执行 `steam remove-cert`。

2026-10-15 验证边界：初版 35 项测试已通过；保留 CA 的流程已连续完成两轮实际 Steam 启动与正常退出验证，第二轮复用同一证书和 DPAPI 私钥，退出后 Hosts 字节与属性恢复、80/443 释放、后台和临时会话配置删除。商店、社区和 API 的默认系统信任 HTTPS 请求均返回 200，并观察到实际 Steam 流量经代理返回 200。主程序编译为 0 警告、0 错误。本机测试 DLL 重编译后仍被火绒隔离，告警尚未消除或经厂商复核；完整回归由标准 Windows CI 执行，安装包不包含测试程序集。Windows curl 严格撤销检查因本地证书未提供 CRL 而失败，尚不代表所有客户端证书策略均通过。

上述验证对应范围收敛前的规则，API 当时仍被接管；本次 12 域网页策略和游戏下载隔离的运行时结果须单独验证。

此版本不实现远程规则订阅、伪装 SNI、第三方讨论修复脚本、HTML 注入和跨域桥。Steam 游戏下载、更新、UDP 和游戏联机保持原链路；depot 下载路径不得进入网页上游。固定域名列表和本地验证不能代替 Steam 客户端实际访问的运行时验证。

## 关键文件

- `AppProxyHelper/AppProxyConfig.cs`：配置模型。
- `AppProxyHelper/ConfigLoader.cs`：配置加载、保存、验证和 Chromium 参数整理。
- `AppProxyHelper/ProcessProxyLauncher.cs`：目标进程启动和环境变量注入。
- `AppProxyHelper/ProxyEnvironmentProfile.cs`：统一生成 Chromium 参数、HTTP(S)/gRPC 代理环境变量和 no-proxy 变量。
- `AppProxyHelper/KnownEditorProxySettings.cs`：同步 Cursor、Antigravity、Antigravity IDE 的 VS Code 风格代理设置，并持久化 ChatGPT 后端使用的 `.env` 代理变量。
- `AppProxyHelper/ProxyLauncherScriptGenerator.cs`：生成瘦 `*-Proxy.lnk` 快捷方式（直接指向 `EasyProxy.exe launch` 与本地缓存图标）。
- `AppProxyHelper/AppProxyLauncher.cs`：`EasyProxy launch` 动态启动入口与启动期自愈引擎（最新路径寻址、环境注入、配置同步、MSIX 激活回退、Cindy 单例处理等）。
- `AppProxyHelper/LauncherProfileStore.cs`：持久化及动态解析当前生效的代理配置（`%LOCALAPPDATA%\EasyProxy\launcher-settings.json`）。
- `AppProxyHelper/ShortcutIconCache.cs`：提取并本地缓存目标程序 `.ico` 图标至 `%LOCALAPPDATA%\EasyProxy\Icons\`。
- `AppProxyHelper/TargetApplicationCatalog.cs`：自动发现 ChatGPT、Skydive、Cursor、Claude、Cindy、Antigravity、Antigravity IDE 和 Steam。
- `AppProxyHelper/AntigravityCloudCodeRelay.cs`：Antigravity 系列 CloudCode 本机 relay。
- `AppProxyHelper/AntigravityLanguageServerShim.cs`：Antigravity 主应用自愈 shim 与 Antigravity IDE 哈希隔离 patched server 缓存生成。
- `AppProxyHelper/AppProxyGui.cs`：WinForms GUI。
- `AppProxyHelper/Cli.cs`：命令行入口。
- `AppProxyHelper/SteamProxyCli.cs`：Steam 启动入口、后台管理命令、参数验证和状态展示。
- `AppProxyHelper/SteamProxyProcessController.cs`：Steam 后台进程与提权控制。
- `AppProxyHelper/SteamApplicationLauncher.cs`：准备临时代理会话、启动 Steam，并在 Steam 退出后结束会话。
- `AppProxyHelper/SteamProcessLifetime.cs`：跟踪同安装路径的 Steam 主进程并等待单例转交、更新重启与退出。
- `app-proxy.example.json`：Environment-first 示例配置。

Transparent 相关实现暂时留在仓库中作为历史实现，但不再由配置、GUI、CLI 或打包流程作为主入口使用。

## 维护注意事项

- 生成代理图标时必须保留原图标，只新增 `应用名-Proxy.lnk`，并使用 `ShortcutIconCache` 本地缓存 `.ico`，避免 WindowsApps 更新后图标丢失。
- 快捷方式保持纯壳，不往目标应用目录写入 `.cmd`/`.vbs`/`.ps1`；代理地址与路径解析延迟到 `EasyProxy.exe launch` 启动期动态完成。
- ChatGPT 的 WindowsApps 安装目录包含滚动版本号；不要新增硬编码版本路径，也不要在启动链路调用 `Get-AppxPackage`。优先维护 `TargetApplicationCatalog` 中的注册表 `PackageRootFolder` 查询、包名前缀、publisher id 和版本排序逻辑。
- Antigravity 主应用使用基于内容指纹的自动刷新 shim；Antigravity IDE 使用 `%LOCALAPPDATA%\EasyProxy\AntigravityIDE\cache` 下的哈希隔离 patched language server 副本，不要混用。
- ChatGPT、Claude 优先识别注册表和标准目录中的桌面安装；PATH 回退须检查 Electron resources 目录，防止将同名 Codex/Claude CLI 误识别为桌面应用。
- Antigravity 系列共用 `127.0.0.1:18990` relay；健康 relay 且上游代理一致时可复用，代理地址变更或脚本更新时自动重启。
- 如果新增应用支持，优先判断它只需要 Environment/settings，还是需要类似 Antigravity 的协议 relay 或进程 shim。
- Steam Hosts 操作只维护专用标记区，停止和失败恢复必须保留用户及其他工具的 Hosts 内容；验证不得把启动服务、修改系统 Hosts 或安装证书默认为普通单元测试步骤。
- Steam 保持与其他应用相同的勾选、生成、快捷方式入口；生成不得启动后台服务、修改 Hosts 或安装 CA，运行快捷方式时才处理这些操作。
- Steam 规则只允许网页白名单；读取旧配置时迁移并剔除上述四个排除域名，不得直接复用旧策略后台。策略版本与 depot 下载路径保护必须同步维护，禁止把下载/CDN 修复组或下载服务器发现重新并入网页上游。
- `Steam-Proxy` 随同路径 Steam 主进程的生命周期停止后台、恢复 Hosts 并删除临时会话配置；不能仅等待 Process.Start 返回的短命启动器，也不能结束用户的 Steam 进程。
- CA 首次安装后持久保存并复用，退出不移除证书、私钥或信任；仅临时的 `session-settings.dat` 在会话结束时删除，诊断日志、快捷方式及用户原有显式配置保留。
- Steam CA 只由 Steam 功能管理，运行中拒绝移除信任；日志不得记录用户代理凭据、Steam Cookie 和认证头。
