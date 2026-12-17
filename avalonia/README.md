# Avalonia 客户端

Windows、macOS、Linux（X11）和 Android 控制端共用一套 Avalonia 12 + .NET 11 UI，通过 `rf_*` C ABI 复用 `core/` + `session/` 的会话层；桌面入口在 Windows 是 `remoteflash.exe`，在 macOS 是 `remoteflash`/`remoteflash.app`，在 Linux 是 `remoteflash`。

## 构建要点

- 桌面端先由 CMake 构建 `remoteflash_avalonia_ffi`（Windows/macOS 配置默认开启）产出 `remoteflash_ffi.dll` 或 `libremoteflash_ffi.dylib`。`RemoteFlash.Desktop.csproj` 把原生库、Windows 主机和 FFmpeg 依赖声明为 publish 项，缺少时构建直接失败；使用其他构建目录时传 `-p:RemoteflashNativeDir=<bin 目录>`。
- 桌面端指定 `-r` 发布时默认自包含，运行时使用 JIT；发布目录包含 .NET 运行时、托管程序集和原生依赖。`control.json` 的序列化和账号请求体使用 `JsonSerializerContext`/`JsonObject`。
- Android 先 `dotnet workload install android`，再用 `avalonia/native/android` 生成 `libremoteflash_ffi.so` 放进 `src/RemoteFlash.Android/lib/arm64-v8a/`；x86_64 模拟器包放 `lib/x86_64/` 并用 `-p:RuntimeIdentifier=android-x64` 覆盖。
- 不要把 `RuntimeIdentifiers` 作为 `-p:` 全局属性传给 `publish`：它会传播到 `net11.0` 的 `RemoteFlash.App`/`RemoteFlash.Native` 项目并触发 `MSB3030`。
- 最低支持 Android 9.0（API 28）：vcpkg 的 `arm64-android` triplet 按 API 28 构建 libsodium/libuv，原生库必须用同一 `ANDROID_PLATFORM` 链接，否则报 undefined symbol。
- Linux 桌面端由 `cmake --preset linux-release` 产出 `libremoteflash_ffi.so` 和 `remoteflash_host`，在 Linux 上构建或用 `-r linux-x64` 发布时 `RemoteFlash.Desktop.csproj` 改为打包这两个文件，FFmpeg 和 X11 使用系统库。`Program` 在 Linux 上装 `LinuxSecretStore`、`LinuxVideoHost`（`NativeControlHost` 里的 X11 子窗口，由 `rf_x11_create_video_window` 创建）和空的光标叠加层，远端光标由原生呈现器画进视频帧。与其他桌面端一样自包含发布、运行时用 JIT，不依赖系统 .NET 运行时。
- 仓库根目录的 [build.ps1](../build.ps1) 在 Windows 的 CTest 之后发布桌面端，只改 C++ 时加 `-SkipAvalonia`。
- macOS（仅 Apple 芯片）本机开发用 Homebrew 依赖（`cmake ninja pkg-config libsodium libuv spdlog fmt ffmpeg`）配置 `mac-release` preset，再 `dotnet publish avalonia/src/RemoteFlash.Desktop/RemoteFlash.Desktop.csproj -c Release -r osx-arm64`。CI 用 vcpkg 的 `arm64-osx` 静态 triplet 构建可分发依赖，`tools/macos/build_app_bundle.py` 把自包含发布目录组装为 ad-hoc 签名的 `remoteflash.app` zip；未公证，首次打开仍会有 Gatekeeper 提示。

## 企业套餐与会话画质

桌面端和 Android 登录企业服务后，在「设置」的账号区域打开「我的套餐」。客户端通过 `GET /v1/account/entitlements` 读取套餐、到期时间、生效权益、限制来源和用量。可手动刷新，也会定期更新。已登记的共享主机还通过 `POST /v1/device/policy` 查询本设备的生效策略，设备覆盖规则可能使它与账号套餐不同。

桌面端打开会话工具栏的「画质」，Android 打开「更多 → 画质」。菜单显示主机在当前路径上允许的帧率和视频码率上限，例如 `35.5 Mbps` 或 `500 kbps`，不是实时吞吐量。主机更新策略后，超出上限的选项和未获授权的原画质、自定义画质或自定义帧率会被禁用。临时限制不会覆盖已保存的画质偏好。键盘、剪贴板和文件操作以当前会话协商出的权限为准。

### 原生库升级

桌面发布包和 Android APK 必须随托管客户端一起更新各平台的原生库。新版客户端依赖以下两个 C ABI 入口，声明见 [`rf_ffi.h`](native/include/remoteflash/rf_ffi.h)：

- `rf_fill_media_info_v2(handle, out, count)` 一次读取六个 `int64_t` 元素，依次为编码能力、色度能力、最高帧率、整数 Mbps 提示、精确视频上限（kbps，0 表示无固定上限）和画质权限（位 0/1/2 分别允许原画质、自定义画质、自定义帧率）。`count` 是元素数，不是字节数。成功返回 1；不足六项、空指针或尚无媒体信息时返回 0，不写缓冲区。原 `rf_fill_media_info` 仍只写前四项。
- `rf_effective_allow(handle)` 返回当前生效的会话权限位掩码。无权限或句柄无效时返回 0。
- `rf_can_send_secure_attention(handle)` 在活动主机公布 `kCapSecureAttention` 且会话可发送物理键盘输入时返回 1；`rf_send_secure_attention(handle)` 排队一个 `InputOpKind::SecureAttention`，成功返回 1。服务主机用它发送远端 Ctrl+Alt+Del，便携主机始终返回 0。

## Android 发布签名

.NET Android 默认用 debug 密钥签名，只适合本机调试：不同 CI 机器可能生成不同密钥，无法覆盖升级。正式 APK 由 CI 用仓库 secrets 里的固定 keystore 签名；带 `version` 的 release 构建缺少 secrets 会直接失败，签名校验步骤也会拒绝 debug 证书。

keystore 只需生成一次，生成后务必备份（丢失后无法给已安装用户推送同签名的更新）：

```bash
keytool -genkeypair -v -keystore remoteflash.keystore \
  -alias remoteflash -keyalg RSA -keysize 4096 -validity 10000 \
  -dname "CN=remoteflash"
base64 -w0 remoteflash.keystore > remoteflash.keystore.b64
```

在仓库 Settings → Secrets and variables → Actions 中配置 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD`，以及可选的 `ANDROID_CERT_SHA256`（设置后签名校验会比对 `apksigner verify --print-certs` 输出中的 `certificate SHA-256 digest`，兼容新旧 build-tools 的 `Signer #1` / `V3.0 Signer` 前缀，比较前忽略大小写、空格和冒号）。本地签名构建把密码经环境变量传入，避免出现在命令行和日志里；`pull_request` 构建不读 secret，继续用 debug 签名。配置签名后需要先卸载旧的 debug 安装包才能覆盖升级。

### 本地构建与验证

用当前源码生成 x86_64 模拟器 APK（`lib/` 被 `.gitignore` 忽略，不要提交生成的 `.so`；`ANDROID_PLATFORM=android-28` 要与 vcpkg 的 Android 依赖一致）：

```sh
cmake -S avalonia/native/android -B build/android-native-x64 \
  -DCMAKE_TOOLCHAIN_FILE="$ANDROID_HOME/ndk/28.2.13676358/build/cmake/android.toolchain.cmake" \
  -DANDROID_ABI=x86_64 -DANDROID_PLATFORM=android-28 -DCMAKE_BUILD_TYPE=Release
cmake --build build/android-native-x64
mkdir -p avalonia/src/RemoteFlash.Android/lib/x86_64
cp build/android-native-x64/libremoteflash_ffi.so avalonia/src/RemoteFlash.Android/lib/x86_64/
dotnet publish avalonia/src/RemoteFlash.Android/RemoteFlash.Android.csproj \
  -c Release -f net11.0-android37.0 -p:RuntimeIdentifier=android-x64 \
  -p:AndroidPackageFormat=apk -o build/android-apk-smoke
```

签名校验复用 CI 的 `tools/android_verify_apk.py`（从输出目录优先选择 `*-Signed.apk` 并用 SDK 的 `apksigner` 验证）：

```sh
python3 tools/android_verify_apk.py --apk-dir build/android-apk
python3 tools/android_verify_apk.py --apk-dir build/android-apk --require-release --cert-sha256 <SHA256>
```

`--require-release` 会拒绝 `CN=Android Debug` 证书，给出 `--cert-sha256` 或 `ANDROID_CERT_SHA256` 时还会比对证书指纹。本地用临时 keystore 发布签名包时传 `-p:AndroidKeyStore=true -p:AndroidSigningKeyStore=<keystore> -p:AndroidSigningKeyAlias=<alias> -p:AndroidSigningStorePass=env:ANDROID_KEYSTORE_PASSWORD -p:AndroidSigningKeyPass=env:ANDROID_KEY_PASSWORD`，密码只经环境变量传入。

模拟器冒烟脚本（不依赖主机或中继服务）：

```sh
python3 tools/android_smoke.py build/android-apk-smoke/com.remoteflash.avalonia-Signed.apk \
  --avd Medium_Phone --timeout 300
```

脚本需要 Android SDK 的 `platform-tools/adb` 和 `emulator`、一个与 APK ABI 匹配的 AVD（这里是 x86_64 system image），以及可用的硬件虚拟化（Linux KVM、Windows WHPX 或 macOS Hypervisor）。它用 `-no-window -no-audio -no-boot-anim -gpu swiftshader_indirect` 启动无头模拟器，重新安装 APK，解析并启动 launcher activity，检查进程存活、`dumpsys activity activities` 当前 resumed 包含 `com.remoteflash.avalonia`、logcat 无本包 `FATAL EXCEPTION`，并在成功、失败或超时后关闭自己启动的模拟器；`--timeout` 是整个流程的总超时。该检查没有加入默认 PR 工作流，CI 如需运行需要具备 KVM、对应 system image 和 AVD 的专用 runner。

## 界面结构

- 控制中心只有三个目的地：「设备」（默认落地页，账号设备、已保存设备和最近连接合并成一个列表，按最近连接排序）、「共享本机」、「设置」（账号、连接方式、本机共享参数、客户端、关于）。桌面用左侧栏，手机用底部栏；`MainViewModel.SelectedTabIndex` 是唯一导航状态，0/1/2 对应这三页。
- 已保存设备（`control.json` 的 `Devices`）有两种形状：`Id` 为 9 位设备 ID（跨网络走中继），或 `Host`+`Port` 为局域网直连地址；两者都用 `ManagedDevice.Key`（设备 ID 或 `host:port`）作为密码缓存键，和 `RecentConnection.Target` 一致。直连设备的首次连接确认指纹写入 `known_hosts`，删除设备不会清除指纹。
- 连接密码、快速连接、分享设备和断开确认都是 `MainView` 里的页内弹层，主窗口的关闭确认在 `MainWindow` 的页内浮层；都不开 `Window` 对话框：Android 没有独立对话框窗口。指纹确认同样在页内。
- 会话页的统计、进度和操作条都是围绕视频的独立行，不能覆盖视频矩形；工具栏可隐藏，全屏时自动隐藏，通过顶部手柄恢复。
- 桌面端会话可从「更多」菜单分离为独立窗口（`DetachedSessionWindow`）：每个会话只有一个 `SessionView` 实例，经 `SessionViewModel.HostedView` 在主窗口标签区和分离窗口之间移动，原生视频子窗口随顶层窗口重建而不是复制；关窗、点标签或菜单「回到主窗口」都停靠回来，会话不中断。分离窗口有自己的断开确认浮层（主窗口的页内弹层可能收在托盘里）；剪贴板同步只属于当前获得焦点的窗口里的会话（`MainViewModel.ClipboardOwner`）。标签也支持浏览器式手势：右键出分离/断开菜单，按住标签拖过 10px 分离，拖分离窗口里会话页标题栏上的目标名放回主窗口任意位置即停靠（经 `SessionViewModel.DockDragFormat` 进程内拖拽）。Android 不提供分离。
- 视频宿主（`NativeControlHost`）在握手完成且没有待确认指纹时才创建，创建后立即请求关键帧；握手期间提前创建会让原生子窗口挡住指纹确认。
- 剪贴板按钮只在 Android 显示（桌面自动同步）；断开按钮是危险样式，不是主按钮。

## 外观与主题

- 语义色放在 `App.axaml` 的 `ThemeDictionaries`（浅色、深色各一套），页面和样式只用 `DynamicResource`，所以切换外观只换变量、不换样式。「设置 → 外观与显示」写入 `ControlSettings.Appearance`（0 跟随系统 / 1 浅色 / 2 深色）；`REMOTEFLASH_APPEARANCE=light|dark|system` 只覆盖运行时，不写设置。
- 控件外观交给 Fluent 模板，组件样式在 `Styles/AppStyles.axaml` 里用选择器 + setter 和 Fluent 资源键覆盖（`ToggleSwitch*`、`Button*` 等），不手写整套控件模板。会话页在 `ThemeVariantScope` 里固定深色并使用 `Session*` 画刷，不跟应用外观。
- 窗口标题栏、边框和缩放保持各系统原生：不设 `ExtendClientAreaToDecorationsHint`，也不自绘交通灯；只有会话期间把窗口透明级别降到 `None`。
- 桌面侧栏用 `ExperimentalAcrylicBorder`（`BackgroundSource="Digger"`），根 Grid 不画背景，只有页面列画不透明底。
- Avalonia 类型选择器只匹配控件的 `StyleKey`，不匹配派生类型：`Button.fold` 不会命中 `Avalonia.Controls.Primitives.ToggleButton`，要写 `ToggleButton.fold`（或 `:is(Button)`）。Fluent 的 ToggleButton 主题还会按状态直接给 `PART_ContentPresenter` 设背景并默认左对齐，样式里要按状态重述。

## 限制与注意事项

- Avalonia 不能把控件画在外来的原生视频窗口/视图上：统计信息放在视频区域外；Windows 远端光标用独立的 click-through owner 窗口绘制，Android 画在 Avalonia 叠加层，macOS 用忽略鼠标事件的独立 NSWindow 绘制远端光标。
- Android 的视频 `SurfaceView` 和 Avalonia 自己的渲染 `SurfaceView` 是同一个窗口里的两个 surface，同层时顺序未定义（实际上后加的在上）。`MainActivity` 在窗口 attach 前把 Avalonia 层提到 media overlay 层，会话页和顶层背景在会话期间必须保持透明，否则会盖住画面。
- Android 15 起应用强制 edge-to-edge，`AdjustResize` 不再缩小窗口，软键盘只以 `IInputPane` 的遮罩矩形上报。`MainView` 用 `InputPaneAwareDecorator`（`Behavior="Resize"`）把遮罩高度变成根内容的下内边距，整页和视频区跟着键盘动画一起上移；原生视频 surface 由 Avalonia 布局重新排布，所以画面是被挤压而不是被键盘盖住。旧设备仍由窗口自身缩放，遮罩矩形与页面不相交，不会重复扣减。
- Windows 桌面 head 在 `NativeControlHost` 中创建 `HTTRANSPARENT` 子窗口，鼠标/键盘仍由 Avalonia 接收。Avalonia 会在顶层窗口和视频子窗口之间插入一个 holder 子窗口；holder 也要置为命中测试透明（`WS_EX_TRANSPARENT` 加 `WM_NCHITTEST` 返回 `HTTRANSPARENT`），否则只有滚轮能到 Avalonia（滚轮发给焦点窗口），点击和指针移动会被 holder 吞掉。macOS 使用命中测试返回 `nil` 的 `NSView`，事件沿 responder chain 回到 Avalonia；普通按键可转发，但系统快捷键（Cmd+Tab、Mission Control 等）不能被普通应用捕获。
- 键盘钩子只在视频有焦点且窗口激活时安装，失焦、最小化或断开时必须释放。
- 输入用 HID usage：Avalonia 的 `PhysicalKey` 直接映射，不依赖 Windows 扫描码和键盘布局。
- 自动化环回用的 `REMOTEFLASH_*` 环境变量只在测试时设置，常用项见 [AGENTS.md](../AGENTS.md) 的验证表。
- 待实现和待验证项见 [TODO.md](../TODO.md)。
