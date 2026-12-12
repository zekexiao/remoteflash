# remoteflash_master (.NET)

master 负责 UDP/TCP 发现与配对、设备 ID 绑定、审计、企业账号控制面和管理控制台；线格式与 C++ forwarder 兼容。参数列表见 `--help`（`--flag=value` 和 `--flag value` 都可用）。

master 只有企业模式一种：没有 `--mode` 开关，不开放中继，也不接受访问密钥。每个部署就是一个组织，电脑靠注册链接登记，连接靠企业会话授权。数据库二选一：PostgreSQL（`REMOTEFLASH_POSTGRES`，Npgsql 连接串）或 SQLite 文件（`REMOTEFLASH_SQLITE`，数据库文件路径），两者同时设置会直接退出。

## 运行要点

- 需要 .NET 11 SDK（构建）或 ASP.NET Core 11 运行时。CMake 预设会调用 `dotnet publish` 输出到 `build/win-release/bin/master`，与自包含 Avalonia 客户端和 forwarder 的运行时分开。
- 启动必需项：`--deployment-id`（稳定的部署标识，1–128 个 ASCII 字母、数字、`-` 或 `.`）、`--public-addr`（客户 API 监听地址）、`--admin-addr`（私有控制台监听地址，必须与 `--public-addr` 用不同端口）、`--account-dir`（账号签名密钥目录）、转发密钥（`--forwarder-secret` 或 `--forwarder-secret-file`）、管理密钥（`--admin-key` 或 `--admin-key-file`；`--admin-addr` 是回环地址时可省），以及一个数据库环境变量：`REMOTEFLASH_POSTGRES`（Npgsql 连接串）或 `REMOTEFLASH_SQLITE`（数据库文件路径）。任何一项缺失都会在启动时退出，未知参数同样直接退出。完整参数见 `--help`。
- `--admin-addr` 不是回环地址时必须提供 `--admin-key`；生产环境把控制台留在 `127.0.0.1`，经 SSH 隧道或带认证的反向代理访问。管理密钥默认只放会话存储，勾选“记住此浏览器”才写 `localStorage`。
- 密钥不要放进命令行：`--admin-key`、`--forwarder-secret`、`--token-secret` 都有对应的 `--*-file` 形式，也可用 `REMOTEFLASH_ADMIN_KEY`、`REMOTEFLASH_FORWARDER_SECRET`、`REMOTEFLASH_TOKEN_SECRET` 环境变量。显式给出的值参数优先（即使是空值），同时给出值参数和文件参数会直接报错。forwarder 侧对应 `--master-secret-file`。
- 登录失败按邮箱（15 分钟内 5 次）和来源地址（10 分钟内 40 次）限流，封禁期间返回 `429` 和 `Retry-After`；封禁期间的重试不再写审计表。公开写接口（`/v1/signin`、`/v1/signin/start`、`/v1/signin/poll`、`/v1/join`、`/v1/join/claim`、`/v1/devices/refresh`、`/v1/device/policy`）另有按来源地址的固定窗口限流，超限直接返回 `429`，请求不会进入处理器。
- `--trusted-proxy <cidr,...>` 声明反向代理：只有对端属于这些网段时 master 才读取 `X-Forwarded-For`（取最右侧的非代理地址）。不配置时该请求头被忽略，限流和审计都按对端地址归因——放在反代后面却不开这个参数，等于所有用户共用一个限流桶。
- master 起两个 HTTP 监听器：客户 API 走 `--public-addr`，私有控制台走 `--admin-addr`。两者端口必须不同，生产环境只把客户 API 放到 HTTPS 反向代理后面，控制台留在回环或私网。
- Docker 镜像内的 `remoteflash_master` 是启动 `dotnet /app/remoteflash_master.dll` 的包装脚本；部署用仓库根目录的 [Enterprise Compose](../../docker-compose.enterprise.yml) 或预编译镜像的 [Release Compose](../../docker-compose.release.yml)。

## 客户 API 与私有控制台

- 客户 API（`--public-addr`）：`GET /v1/meta`（无鉴权能力发现）、`POST /v1/signin/start`、`POST /v1/signin/poll`、`GET|POST /v1/signin`（未配置 OIDC 时的密码登录页）、`/v1/oidc/callback`（仅 IdP 重定向地址）、`GET /join`（说明页）、`POST /v1/join`、`POST /v1/join/claim`、`POST /v1/devices/refresh`、`POST /v1/device/policy`、`GET /v1/devices`、`DELETE /v1/devices/{deviceId}`、`POST /v2/devices/{deviceId}/session-grants`、`POST /v1/logout`、`GET /v1/me`。旧的注册、登录、登记码、领取、地址簿、设备票据和设备共享接口都不再存在，未知路径返回 `404`。
- 私有控制台（`--admin-addr`）：静态控制台页面，`/api/*`（状态、审计、解除绑定、转发服务排空、组织、注册链接、设备控制策略、会话租约）和 `/v1/admin/*`（账号管理）。部署管理员用 `X-Admin-Key` 调用；组织管理员用登录后的 bearer token 调用 `/admin/v1/orgs/*`。
- `GET /healthz` 在两个监听器上都有，检查数据库、UDP/TCP 发现循环和过期清理循环，任一失败返回 `503` 及失败项，供负载均衡和容器健康检查使用。

## Enterprise Compose 快速启动

从仓库根目录运行，使用 [环境示例](../../.env.enterprise.example)：

```sh
umask 077
cp -n .env.enterprise.example "$HOME/.remoteflash-enterprise.env"
chmod 600 "$HOME/.remoteflash-enterprise.env"
# 编辑此文件：设置稳定的部署 ID、客户端可达的 IPv4，以及两个密钥文件的路径。
printf '%s' "$(openssl rand -hex 32)" > forwarder_secret
printf '%s' "$(openssl rand -hex 32)" > admin_key
chmod 600 forwarder_secret admin_key
docker compose --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.enterprise.yml up -d --build
curl --fail --retry 10 --retry-connrefused http://127.0.0.1:8080/healthz
```

[模板](../../docker-compose.enterprise.yml) 启动一个 Master、两个 Forwarder 和 PostgreSQL。登录服务器回环的 `http://127.0.0.1:8081` 确认两个转发地址已登记并创建首个账号；只把 `127.0.0.1:8080` 的客户 API 放到 HTTPS 反向代理后面，并把 `REMOTEFLASH_TRUSTED_PROXY` 设成 master 看到的代理地址。防火墙、增加 Forwarder 和备份见[部署指南](../../docs/build-and-deploy.md#enterprise-部署一个-master多个-forwarder)。

## Enterprise 接入测试

- master 要求 `--deployment-id`、`--public-addr`、`--admin-addr`（端口须与 `--public-addr` 不同）、`--account-dir`、转发密钥（`--forwarder-secret` 或 `--forwarder-secret-file`）、管理密钥（`--admin-key` 或 `--admin-key-file`）及一个数据库环境变量：`REMOTEFLASH_POSTGRES`（Npgsql 连接串）或 `REMOTEFLASH_SQLITE`（数据库文件路径）。不要把连接串或密钥写入命令行或日志。此模式不开放注册和 AccessKey 接入。
- `--public-addr` 提供客户 API，应经 HTTPS 反向代理发布；`--admin-addr` 必须使用另一个端口，保持在回环或私网，绝不能从客户代理转发。使用单独的数据库；启动会自动建表并写入部署标记，并拒绝其他 deployment ID 或同库上的并行 master（PostgreSQL 用会话级 advisory lock，SQLite 用库文件旁的独占锁文件）。
- 新客户端从 `POST /v1/signin/start` 开始浏览器登录，并用 `POST /v1/signin/poll` 取回会话。配置 OIDC 时 start 返回 IdP 页面；未配置时返回 master 的 `/v1/signin?state=...` 密码页，用户在浏览器输入邮箱、密码和客户端显示的验证码。Enterprise 不开放旧的 `/v1/login`、`/v1/oidc/start` 或 `/v1/oidc/poll`；`/v1/oidc/callback` 仅是 IdP 重定向地址。新客户端要求 master 提供 `/v1/signin/*`。
- OIDC 配置：`--oidc-issuer`（发行者 URL）、`--oidc-client`（client ID）、`--oidc-redirect`（客户 HTTPS 入口的 `/v1/oidc/callback`）和 `--oidc-admin-origin`（私网控制台 HTTPS origin）；机密客户端可通过 `REMOTEFLASH_OIDC_SECRET` 配置密钥。回调采用授权码 + PKCE；反向代理不得记录回调查询参数。启用 OIDC 后浏览器登录转向 IdP，且不开放密码登录；数据库绑定 issuer 和 client ID。仅本机测试允许使用 HTTP 回环 URI。
- 使用 `X-Admin-Key` 向私网 `POST /admin/v1/orgs` 提交 `name`、OIDC `subject`，及已有导入账号的 `member` ID 或新账号的 `email` 来初始化组织。使用 IdP 提供的 subject，不使用邮箱匹配 IdP 身份。组织管理员通过私网 API 添加成员、管理组与设备策略并查看审计；每个账号属于一个组织。未配置 OIDC 时，部署管理员在控制台“账号”页添加账号，或用 `X-Admin-Key` 向 `POST /v1/admin/users` 提交 `email`、`password` 和可选 `role`；第一个账号会创建组织并成为该组织的管理员，之后的账号默认以 member 身份加入唯一的已有组织。密码在同一控制台重置。
- Enterprise 发现和受管主机仅接受 v6 会话授权。已登录的客户端使用本次连接的 Ed25519 公钥调用 `POST /v2/devices/{deviceId}/session-grants`，在加密握手中提交授权及私钥持有证明。主机配置 `--server-mode enterprise --deployment-id <id> --issuer-key <key>`，并使用该组织的设备证书；不接受密码连接和旧的会话票据。旧票据即使已签发，也不能用于 Enterprise 发现。
- 受管会话最长租约为 30 秒。客户端用相同公钥和 `session_id` 续租；主机只在原加密路径上接受续租。管理员可调用 `POST /admin/v1/orgs/{orgId}/sessions/{sessionId}/revoke`，拒绝后续续租及发现。在线主机最迟于最后收到的租约到期时关闭会话；不依赖客户端主动断开。
- 单元测试和中继端到端测试默认使用临时 SQLite 数据库。设置 `REMOTEFLASH_TEST_POSTGRES` 后，单元测试还会在 PostgreSQL 临时 schema 中运行，非 OIDC 的中继端到端测试则改用指定的 PostgreSQL 数据库。未配置时跳过 PostgreSQL 断线恢复用例。端到端测试使用不同部署 ID，运行时请为每个部署提供独立的空测试库或 schema。
- `enterprise_oidc_e2e` 需要 OpenSSL 和本地端口 47826，Linux 的 `enterprise_session_grant_e2e` 另需 Xvfb 和 xauth。两者默认也使用临时 SQLite 数据库，可通过 `REMOTEFLASH_TEST_POSTGRES_OIDC` 指定专用 PostgreSQL 数据库。

## 对比 forwarder 转发吞吐

在仓库根目录运行以下命令，将旧版和新版可执行文件路径替换成同一构建配置的两个版本。脚本逐个启动本地 forwarder，通过测试密钥配对，预热后按接收端校验通过的有效载荷计算 MiB/s，输出每轮结果及中位数。请在独立测试机上运行，转发器会短暂监听随机端口。

```powershell
python tests/forwarder_throughput.py old.exe new.exe --sizes 1200 128 --mib 64 --rounds 5
python tests/forwarder_throughput.py old.exe new.exe --udp --sizes 1200 --mib 16 --rounds 5
```

TCP 使用单对连接连续发送约 64 KiB 的数据块，UDP 每次发送 128 包再接收校验。两种负载均走回环，结果包含测试程序和本机网络栈的开销。实际远程桌面还受编码速度、网络延迟和丢包影响。

## Enterprise 注册链接与设备控制策略

- 注册链接由组织管理员签发，形如 `https://<public-origin>/join#<token>`。token 在 URL fragment 里，反向代理和服务器日志都看不到；数据库只存它的 SHA-256，链接本身只在签发时返回一次。链接可限制使用次数和有效期，随时可撤销；创建者离开组织或被停用后链接不再解析。
- `--public-origin` 是控制端调用的客户 API HTTPS origin（不带路径，回环允许 http），`--public-relay` 是主机和控制端登记、查找用的中继端点（默认取 origin 主机加 `--port`）。两者都是可选启动参数：升级的部署照常启动，只在签发注册链接时返回 `409 public_origin_missing`。`/v1/meta` 同时下发 `relay` 和 `account_origin`。
- 公开端点（客户 API 监听器）：`GET /join` 是不含 token 的说明页；`POST /v1/join` 读链接授权的内容而不消耗次数；`POST /v1/join/claim` 用 `token` 加主机公钥登记本机，返回设备 ID、设备证书、刷新凭据和控制策略；`POST /v1/device/policy` 用设备自身凭据（`device_id`、`refresh_token`、主机公钥）读策略，凭据无效返回 `401 bad_device_credential`。
- **能不能远程别的电脑由主机自己的开关决定**：注册链接不携带控制策略，主机在 `POST /v1/join/claim` 的请求体里上报自己的 `allow_control`，服务器把它写成这台设备的初始控制策略并在响应里回显。组织管理员之后仍可在控制台或私网 API（`PUT /admin/v1/orgs/{orgId}/devices/{deviceId}/control`）改写策略。
- 管理端点：组织管理员用私网 `POST|GET /admin/v1/orgs/{orgId}/join-links`、`POST /admin/v1/orgs/{orgId}/join-links/{linkId}/revoke`、`PUT /admin/v1/orgs/{orgId}/devices/{deviceId}/control`；未配置 OIDC 的部署由部署管理员用 `X-Admin-Key` 调 `GET /api/orgs`、`GET|POST /api/join-links`、`POST /api/join-links/revoke`、`POST /api/devices/control`。控制台的「注册链接」页签和 Enterprise 控制台的 Registration links 面板走同一组接口。
- 设备控制策略按设备存储在 `enterprise_device_control`，决定这台电脑能不能远程别的电脑；远程他人仍然必须登录。没有策略行的旧设备默认允许，升级不会静默锁死现有部署。控制端在会话期间每分钟用设备凭据重读策略，撤销后会结束正在进行的出站会话。

## 多转发服务调度

- 单个 master 管理多台 forwarder，不做多 master 高可用。forwarder 每 5 秒向 master 发送 Hello，并在原 51 字节报文后追加带 HMAC 的扩展字段（版本、活跃配对数、区域）；旧 master 只读前 51 字节，旧 forwarder 不带扩展时按最近 90 秒分配数估算负载。
- forwarder 用 `--region NAME`（字母、数字、`.`、`_`、`-`，最长 32 字节）声明区域；master 用 `--regions sh=10.0.0.0/8,bj=192.168.0.0/16` 把主机和客户端的来源地址映射到区域（最长前缀优先）。查找时只在 12 秒内有心跳且未排空的节点中选择：与主机、客户端区域都匹配的优先，其次负载最低，并列时轮询。
- 控制台“中继”页列出每个节点的区域、状态、活跃连接和心跳，“排空”后已有会话继续转发、新配对不再分配，排空状态写入数据库并在重启后保留；Enterprise 模式下同页列出所有组织的活跃会话租约，可一键撤销。管理接口为 `POST /api/forwarders/drain`（`{"endpoint":"ip:port","draining":true}`）、`GET /api/sessions` 和 `POST /api/sessions/revoke`；组织管理员可用 `GET /admin/v1/orgs/{orgId}/sessions`。OIDC 模式下部署控制台在私网 `/deployment`。

## 数据

- 所有状态都在一个关系数据库里：设备 ID 绑定、组织、账号、设备证书、会话授权和审计事件。持久层是 EF Core，两个后端共用 `Database.cs` 里的同一个模型；启动时在空库上自动建表，同一数据库只允许一个 master 写入。
- **schema 与旧版不兼容。** 持久层从手写 SQL 换成 EF Core 后表结构变了，master 不迁移旧库：启动时发现库里已有本 master 没建过的表会直接退出，要求换用空库。升级前先备份旧数据库。
- PostgreSQL 与 SQLite 的差别只有部署锁：前者用会话级 advisory lock，后者用库文件旁独占打开的 `.lock` 文件。其余查询都是可移植的 LINQ；`byte[]` 的等值比较不放在查询里（两个 provider 都不保证翻译），调用方取回候选行后用 `SequenceEqual` 比较。
- `--account-dir` 保存 `account.ed25519`（32 字节 ed25519 seed，保持机密，权限 0600）和 `account.pub`（base64 公钥，启动时打印）。这个密钥签发设备证书和会话授权，数据面只用公钥离线验证。

## 构建和测试

- `dotnet build` / `dotnet test relay/master/tests/RemoteflashMaster.Tests`；CTest 以 `relay_master_unit` 运行同一套测试。
- `HttpMiddlewareTests` 用 `DefaultHttpContext` 和与生产共用的 `UseMasterHttpContract` 注册构建管道，覆盖安全响应头（200/404/429/500）、`AccountException` 的 JSON 错误、公开写限流（429 与 `Retry-After`、GET/HEAD 和未配置路径放行、两个监听器共享同一 `RequestLimiter`）、未处理异常只映射账号路径（含 `HasStarted` 时不重写和取消不吞）。`tests/admin_e2e.py` 仍是真实监听器上的合同测试，`tests/enterprise_admission_e2e.py` 覆盖两个监听器的路由隔离。
- 端到端用例复用 `tests/` 下的 Python 脚本，把发布目录作为参数传入，目录里需同时有 `remoteflash_forwarder.exe`、`uv.dll`、`libsodium.dll`、`spdlog.dll`、`fmt.dll`。
- 框架依赖发布需要能找到 .NET 运行时；未把运行时加入系统 `DOTNET_ROOT` 的终端先设置它，或在 CI 里用 `dotnet publish --self-contained`。

## 实现说明

- 两个监听器共用同一套 HTTP 横切逻辑，位于 `relay/master/Http/` 的标准 ASP.NET Core 中间件，由 `AdminServer.StartAsync` 按顺序注册：`SecurityHeadersMiddleware` 给每个响应（含 404、429 和错误响应）加安全头；`HttpErrorMiddleware` 把 `AccountException` 转成既有 JSON 错误，并只对账号路径和 `/healthz` 把未处理异常转成 500，`OperationCanceledException` 原样抛出；`PublicWriteThrottleMiddleware` 在处理器之前对公开写端点按来源地址限流，超限直接 429 并带 `Retry-After`。`AdminServer` 只保留监听器生命周期、路由表和鉴权顺序。
- 响应写入集中在 `HttpResponses`：JSON 固定 `application/json; charset=utf-8` 加 `Cache-Control: no-store`，文本固定 `text/plain; charset=utf-8`，空 404 不写 body；端点和中间件共用同一实现，避免两套写法漂移。
- 限流仍是 `Master.Requests` 的同一张共享固定窗口表（`PublicWriteLimits` 只保存路径到上限的映射），GET/HEAD 和未配置路径不限流。反向代理下的来源地址继续由 `HttpAudit.RequestHost` 按 `--trusted-proxy` 计算。
- 这些行为不交给框架自动处理：`tests/admin_e2e.py` 在真实监听器上核对 URL 大小写和尾斜杠、401/403/404/405 的顺序、响应不带 `Allow` 头、Content-Type/Cache-Control，文本 body 逐字节比较、JSON body 解析后按对象比较；其中的 429 来自密码失败限流，不是公开写接口限流，通用 500 路径过滤由 `HttpMiddlewareTests` 覆盖。两个监听器的隔离由 `tests/enterprise_admission_e2e.py` 核对。换成 MVC 或默认错误处理会改变这些响应。
- 账号 Ed25519 使用 BouncyCastle，与 C++ 主机的 libsodium 签名互通。
- 密码使用 PBKDF2-HMAC-SHA256，迭代次数随用户记录保存。
- 管理密钥比较使用固定时间比较；审计文本会去掉控制字符并按 rune 截断。
