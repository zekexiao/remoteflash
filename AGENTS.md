# remoteflash 开发指南

remoteflash 是远程桌面项目：Windows/Linux（X11）主机 C++20，Windows/macOS/Linux/Android 控制端 Avalonia 12 + .NET 11，中继为 master（.NET）+ forwarder（C++）。

- [README.md](README.md)：用户安装和连接设备。
- [构建与部署参考](docs/build-and-deploy.md)：源码构建、部署中继和发布。
- [TODO.md](TODO.md)：待实现和待验证的工作。
- [avalonia/README.md](avalonia/README.md)、[relay/master/README.md](relay/master/README.md)：各自的构建要点和限制。

## 跨组件约束

- 协议变更要同时覆盖 Windows 主机、共享会话层、Android FFI、master 和 forwarder。线格式以 `core/include/remoteflash/protocol.h`、`relay_protocol.h` 和固定字节测试为准。
- 单包上限 1200 字节（IPv6 最小 MTU 和 WireGuard 隧道内都装得下）；带密钥的 `Hello` 和带签名的 `KeyReply` 各切成两片 `HandshakePart`。改动这些长度时同步更新固定字节测试、`relay/master/AccountService.cs` 和 Compose 文档。
- `Register`/`LookupId` 的认证尾部（`AccessKey` 或 `Account`）长度变化同样要同步这三处。
- master 和 forwarder 各自发布 UDP/TCP 端口，NAT 探测使用 master 的 UDP 端口加 2；改 [Compose](docker-compose.enterprise.yml)（独立 Forward 见 [docker-compose.forward.yml](docker-compose.forward.yml)）时同时检查对外映射和 forwarder 宣告的端口。
- `core/` 和 `session/` 的源文件列表在 `cmake/RemoteflashSources.cmake`，Windows 与 Android 构建共用。
- 文件浏览器用 `ReliableApp` 标签 15–23 和能力位 `kCapFileBrowse`（bit 8）、`kCapFileModify`（bit 9）。客户端 `SessionOpen` 按当前模式携带允许的权限位（包括文件浏览与修改位），主机仍按能力交集、策略和授权校验；`FileMeta` 采用单一明确布局，始终编码目录长度（0 表示默认接收目录）、flags 和哈希存在标记，拒绝旧短布局、未知 flags 和多余字节，普通上传始终携带哈希并等待 `FileVerifyResult`，剪贴板暂存保留可选的真实哈希。改动这些标签、位或字段时要同时覆盖主机、会话层、Android FFI、桌面/Android 文件页和固定字节测试。

## 安全与授权边界

- 设备 ID 模式用 master 下发的公钥或本地 pin 校验 `KeyReply` 签名。按 IP 直连没有 master：首次连接显示指纹，用户确认后写入 `known_hosts`，确认前不派生会话密钥、不发加密流量，之后强制验签，未签名或指纹变化的 `KeyReply` 一律拒绝。
- 授权状态以会话为边界。离散输入、IME 编辑和指定版本粘贴走有序 `InputOp`，实时指针移动走 `PointerMove`；文件进度按 `FileResult` 的写入结果计算，可靠分片 ACK 只确认重组。
- 便携模式的中继访问密钥经环境变量 `REMOTEFLASH_HOST_RELAY_KEY` 传给主机（服务模式仍用 `--relay-key`），密钥不进进程命令行。
- 临时密码只经 stdout 的 `@event`/`consoleOnly` 输出，不写文件日志。
- 平台保护器（Keystore/DPAPI）必须在 `MainViewModel` 构造前装好（Android 在 `RemoteFlashApplication`）；保护器缺失时不得回写加密 blob。

## Windows 媒体和输入

- AMF 运行时调整码率要重建编码器和转换器并请求关键帧；NVENC 支持运行时重配置。
- 有依赖关系的编码帧按完整链处理：丢帧在编码前进行，或清理依赖链并请求新关键帧。
- UDP 视频按码率节奏发送分片；NACK 优先覆盖已证实缺失的中间分片，尾部分片等较新的帧或发送宽限期。
- NV12 纹理数组按切片创建 SRV，以兼容 AMD。
- 输入坐标先按客户端实际视频矩形映射，再按主机采集输出区域还原；失焦时发送 `ReleaseAll`。
- 视频有焦点且会话激活时安装 `WH_KEYBOARD_LL`，Win、Alt+Tab 等全局快捷键只作用于主机。钩子必须在失焦、最小化或断开时释放，并放行 `LLKHF_INJECTED` 事件以免本机环回回显。`Ctrl+Alt+Del` 和安全桌面不经过该钩子：远端 SAS 走 `InputOpKind::SecureAttention`，由 Windows 服务进程在 `SoftwareSASGeneration` 允许服务时调用 `SendSAS`，便携主机不提供该能力。

## Windows 服务和凭据

- 控制中心保持普通权限。非提权 `start` 收到 `elevation-required` 后用 `--service-elevate-start` 一次性 UAC 助手重发，正常控制中心连接保持打开。管道限制交互客户端的会话归属；控制台会话变化时服务断开旧会话客户端，最后一个客户端断开即停止共享。
- 采集重建前在采集线程调用 `followInputDesktopNow()`；网络线程用节流的 `followInputDesktop()` 跟随输入桌面后再处理光标和输入。
- 永久密码在服务模式下以机器范围 DPAPI 保存，便携模式用用户范围。SYSTEM 主机中文件接收器以控制台用户身份解析 Downloads 并创建上传文件，后续写入沿用已打开的句柄。
- 文件浏览器（`host/file_browser.cpp`、`host/file_access.h`）的每一次磁盘访问都在 `UserImpersonation` 下进行：目录枚举、下载读盘、删除/重命名/新建目录都按控制台用户执行，SYSTEM 主机不会跟随用户放的junction。上传按会话归属键控：有 `SessionOpen` nonce 的客户端跨重连可续传，没有 nonce 的按主机会话 id 键控，两个这样的客户端不会撞同一个文件 id。
- 临时密码默认在首次接受使用该密码的 `SessionOpen` 后轮换，也可按日轮换。

## Linux（X11）

- 主机平台代码在 `host/linux/` 和 `host/media/linux/`，与 Windows 实现共用 `host/platform.h`、`media_backend.h` 等接口；控制端原生代码在 `avalonia/native/linux/`，与 Windows 共用 `avalonia/native/common/rf_ffi_common.cpp` 里的 `rf_*` 实现。
- X11 头文件把 `CursorShape` 定义成宏，包含 X11 头之后、包含 `protocol.h` 之前要 `#undef CursorShape`。
- 键盘按 evdev 码映射（X11 keycode = evdev + 8），用 `hid_keyboard.h` 的 `hidScanToEvdev`/`evdevToHidUsage`。
- 系统 libsodium 缺少 Xwing KEM，Linux 构建必须用 vcpkg 的 libsodium（`VCPKG_ROOT` + `linux-release` 预设）。
- 同一 X 显示上的环回会回显输入，测试时主机跑在另一个显示（如 `Xvfb :1`）。Wayland 尚未支持。

## Android

- `rf_start_v2` 在 .NET 线程池执行，停止和表面切换在 UI 线程；原生解码线程独立持有 `ANativeWindow` 引用并按代次更新。
- MediaCodec 在输入队列等待超时后仍要继续排空输出，静止画面的最后一帧也要显示。
- 退到后台时降低媒体配置，前台恢复预设并请求关键帧。
- 剪贴板读写必须由用户动作触发。

## 构建和验证

Windows 首次配置和中继部署见[构建与部署参考](docs/build-and-deploy.md)。[build.ps1](build.ps1) 配置/构建 `win-release`、运行 CTest 并把 Avalonia 桌面端发布到 `build/win-release/app`，日志写 `build_log.txt`；输出被占用时先关闭当前用户的 `remoteflash*` 进程（不提权），已安装的服务默认不动，服务二进制被锁时直接失败并提示先手动停服务，加 `-Elevate` 才经 UAC 停止服务。开发期间可以直接运行 `build.ps1`：它停掉本机正在运行的客户端/主机是预期行为，不需要先手动关闭，也不要因为它会杀进程而留到单独一步。master 由 CMake 调用 `dotnet publish` 输出到 `bin/master`，与 Avalonia 客户端分开；客户端带 `-r` 时默认自包含 JIT 发布。只构建 forwarder 可设 `-DREMOTEFLASH_BUILD_MASTER=OFF`。

Windows 本机便携回环测试：相关改动需要时可自动进行，无需 VM 或额外确认。用独立测试构建直接启动 `remoteflash_host.exe`，使用已实现参数如 `--port <空闲端口> --password <临时6位密码> --state-dir <临时状态目录> --no-harden-state`（以 `host/main.cpp` 为准，`tests/direct_host_key_e2e.py` 可参考）；端口取空闲测试端口，密码用临时值，状态和日志放临时目录。用本机测试控制端直连 `127.0.0.1:<端口>`；画面检查需要已登录且未锁屏的桌面。默认优先用仓库现有 FFI/探针环回（按需直接跑仓库指定的相应脚本，如 `tests/file_browser_e2e.py`、`tests/direct_host_key_e2e.py`）；桌面 UI 只有在需要验证界面时、且隔离用户环境后才启动（Desktop 启动会写当前用户 `HKCU\Software\Classes\remoteflash` URI 注册并激活现有单实例客户端），不要直接在常用账号启动测试 GUI。不要用控制中心自动共享作为此场景入口，也不要用会关闭现有进程的 `build.ps1` 准备这类测试。只启停自己启动的测试进程并清理自己创建的测试资源，避免影响现有应用、已安装的 RemoteFlash 服务/配置、账号与用户数据；服务专属行为另行验证。

每次提交前，从仓库根目录先运行 `python tools/format.py`，再运行 `python tools/format.py --check`，检查通过后提交，并把本次格式化产生的有效改动纳入提交。CI 使用 `clang-format==21.1.6`，可用 `python -m pip install clang-format==21.1.6` 安装；已有匹配的可执行文件时可用 `CLANG_FORMAT` 指向它。仓库脚本会直接覆盖已跟踪文件；新增 C++ 文件可先用 `python tools/format.py <文件路径>` 单独格式化，或先暂存再运行全库。

| 改动范围 | 对应检查 |
|---|---|
| `core/`、线格式和会话状态 | `ctest --preset win-release --output-on-failure`；协议层核对固定字节样例。 |
| master 或 forwarder | `relay_tcp_e2e`（需 Python 3 和空闲的 47810/47811）、`relay_access_key_e2e`、`account_e2e`、`admin_e2e`，以及 `relay_master_unit`。 |
| Windows UI、渲染、主机 | 用测试凭据环回，检查会话激活、绘制、输入坐标和失焦行为。高帧率用 `python tests/video_fps_e2e.py`（`--min-fps` 默认 100）。优先用仓库 FFI/探针环回；需验证 Avalonia 桌面 UI 时在隔离用户环境启动，并用 `REMOTEFLASH_HOST/PORT/PASSWORD`、`REMOTEFLASH_STATS_STDOUT=1` 连接独立启动的便携测试主机（见上）；`REMOTEFLASH_AUTOSTART_SHARE=1` 走控制中心共享，可能优先使用已安装服务，不作为便携回环入口。 |
| UDP 丢包、TCP 启动、上传 | 在独立测试进程中设 `REMOTEFLASH_DROP_PERCENT=5`、`REMOTEFLASH_TCP_ONLY=1` 或 `REMOTEFLASH_TEST_SEND_FILE`；上传中切路径/重连用 `REMOTEFLASH_FORCE_SWITCH` / `REMOTEFLASH_FORCE_RECONNECT`；端到端弱网用 `python tests/weak_network_e2e.py`。 |
| 文件传输（目录列表、下载、上传到指定目录、文件操作、暂停/继续/取消） | `python tests/file_browser_e2e.py build/win-release/bin --port 47960`（真实主机 + FFI 客户端环回，需要桌面；用 `-DREMOTEFLASH_FILE_BROWSER_E2E=ON` 配置后可登记进 CTest）；`ctest --preset win-release` 覆盖协议固定字节与主机状态机；`dotnet test avalonia/tests/RemoteFlash.App.Tests`。 |
| Linux 主机或控制端 | `cmake --preset linux-release -DREMOTEFLASH_BUILD_MASTER=OFF`、`ctest --preset linux-release`；主机在 `Xvfb :1` 上运行，控制端在另一个显示上连接 `127.0.0.1`，检查画面、点击/键盘、剪贴板双向和窗口缩放。 |
| Android UI 或 FFI | 先用 `avalonia/native/android` 生成 `libremoteflash_ffi.so`，再 `dotnet workload install android` 构建 `avalonia/src/RemoteFlash.Android`；跨端原生行为做真机联调。 |
| macOS UI、渲染、FFI | `ctest --preset mac-release --output-on-failure`，再 `dotnet publish ... -r osx-arm64` 启动客户端；真机连接 Windows 主机核对视频、输入、剪贴板和 Keychain。 |

更新文档时：当前使用方式写 README，协议细节写 `protocol.h`、`relay_protocol.h` 和固定字节测试，后续工作写 TODO。
