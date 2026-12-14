# 正式发布

从 `0.3.0` 起使用正式版本。普通 CI 构建的客户端产物只保留在 Actions，不发布到 GitHub Releases。发布由 GitHub Actions 手动触发，不需要在本地创建或推送 git tag。

1. 合并所有待发布 PR 到 `main`，确认 Actions 通过、[Android 签名 secrets](../avalonia/README.md#android-发布签名)已配置。
2. 在 GitHub 仓库的 **Actions → release** 页面点击 **Run workflow**，分支保持 `main`：
   - **version**：填写版本号（`MAJOR.MINOR.PATCH`，例如 `0.3.1`；误带前缀 `v` 也会自动规范化）。
   - **prerelease**：正式版保持不勾选；勾选时发布为预发行版，不更新 Releases 的 `Latest`，也不覆盖 GHCR 的 `latest` / `<major>` / `<major>.<minor>` 标签。
3. [release 工作流](../.github/workflows/release.yml)会先校验当前提交属于 `main`、版本号合法且远端不存在同名标签/Release，再通过环境变量 `REMOTEFLASH_RELEASE_VERSION` 把版本号传给各平台构建（CMake、桌面端程序集、Inno Setup 安装包、macOS `Info.plist` 和 Android `versionCode`/`versionName` 都直接读取它，不改写仓库源码），构建 Windows x64 安装包（含主机及可选服务）、Linux x64 压缩包（含 X11 主机）、macOS arm64 App 和 Android arm64 签名 APK。全部通过后发布 amd64/arm64 中继镜像到 GHCR，并自动创建 `v<version>` 标签与 GitHub Release，附上各产物及 SHA-256。发布完成后确认 Releases 的 Latest 页面和对应镜像标签。

未设置该环境变量时（本地编译、普通 CI），版本号取 `CMakeLists.txt` 里的兜底值 `REMOTEFLASH_FALLBACK_VERSION`。本地也可以设置 `REMOTEFLASH_RELEASE_VERSION` 编出指定版本。如需同步兜底版本号（`CMakeLists.txt` 和 `tools/installer/remoteflash.iss` 的默认值），可按需运行 `python3 tools/version.py bump <version>`，这不是发版前置步骤。

## 首页下载链接

中英文首页的下载链接默认指向 [GitHub 最新正式版](https://github.com/zekexiao/remoteflash/releases/latest)。页面请求 GitHub 的 `repos/zekexiao/remoteflash/releases/latest` API，显示 `tag_name`，并按平台在 `assets` 中精确匹配安装包。优先使用带版本号的文件名（如 `remoteflash-<version>-setup.exe`，版本号去掉标签前缀 `v`），其次使用固定文件名（如 `remoteflash-setup.exe`）。只有指向本仓库该标签和文件的 `browser_download_url` 才用于直链，`.sha256` 文件不会匹配。

查询期间、请求失败或限流、超过 5 秒未返回时，下载链接保留最新正式版页面地址。只有部分平台缺少匹配附件时，其余平台仍可直接下载。调整发布文件名时请同步更新 `docs/download.js` 的平台映射。

## 客户端更新

客户端启动时及打开期间每隔六小时检查此仓库的最新正式版；可在「设置 → 关于」关闭自动检查。Windows 用户确认下载后，客户端校验安装包 SHA-256，再打开交互式安装程序；已安装用户应沿用原安装范围及服务选项。Linux、macOS 和 Android 打开对应版本的发布页，用户自行更新。Android 原地更新需要新旧 APK 使用同一签名。
