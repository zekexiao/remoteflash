# remoteflash_master (.NET)

master 负责 UDP/TCP 发现与配对、设备 ID 绑定、审计、企业账号控制面和管理控制台；线格式与 C++ forwarder 兼容。参数列表见 `--help`（`--flag=value` 和 `--flag value` 都可用）。

master 只有企业模式一种：没有 `--mode` 开关，不开放中继，也不接受访问密钥。每个部署就是一个组织，电脑靠注册链接登记，连接靠企业会话授权。数据库二选一：PostgreSQL（`REMOTEFLASH_POSTGRES`，Npgsql 连接串）或 SQLite 文件（`REMOTEFLASH_SQLITE`，数据库文件路径），两者同时设置会直接退出。

## 运行要点

- 需要 .NET 11 SDK（构建）或 ASP.NET Core 11 运行时。CMake 预设会调用 `dotnet publish` 输出到 `build/win-release/bin/master`，与自包含 Avalonia 客户端和 forwarder 的运行时分开。
- 启动必需项：`--deployment-id`（稳定的部署标识，1–128 个 ASCII 字母、数字、`-` 或 `.`）、`--public-addr`（客户 API 监听地址）、`--admin-addr`（私有控制台监听地址，必须与 `--public-addr` 用不同端口）、`--account-dir`（账号签名密钥目录）、转发密钥（`--forwarder-secret` 或 `--forwarder-secret-file`）、管理密钥（`--admin-key` 或 `--admin-key-file`；`--admin-addr` 是回环地址时可省），以及一个数据库环境变量：`REMOTEFLASH_POSTGRES`（Npgsql 连接串）或 `REMOTEFLASH_SQLITE`（数据库文件路径）。任何一项缺失都会在启动时退出，未知参数同样直接退出。完整参数见 `--help`。
- `--standby` 让第二个 master 进程等待部署锁，取得锁后再加载账号和套餐快照并启动 HTTP/发现监听器。存储层用 PostgreSQL 会话级 advisory lock（多主机部署推荐）或 SQLite 独占锁文件保证同一时刻只有一个写者；取得锁时把 `rf_leader_lease` 的所有者/代次写入数据库，每个写事务都在事务内校验并锁住该行，旧 master 在锁连接丢失后即使仍能连数据库也无法提交写操作（写调用抛 `LeaderLostException`，健康检查返回 503，需要重启该进程）。没有 `--standby` 时第二个实例仍直接拒绝启动。备实例阻塞在部署锁上，不占用 master UDP/TCP 或 HTTP 端口。
- `--admin-addr` 不是回环地址时必须提供 `--admin-key`；生产环境把控制台留在 `127.0.0.1`，经 SSH 隧道或带认证的反向代理访问。管理密钥默认只放会话存储，勾选“记住此浏览器”才写 `localStorage`。
- 密钥不要放进命令行：`--admin-key`、`--forwarder-secret`、`--token-secret` 都有对应的 `--*-file` 形式，也可用 `REMOTEFLASH_ADMIN_KEY`、`REMOTEFLASH_FORWARDER_SECRET`、`REMOTEFLASH_TOKEN_SECRET` 环境变量。显式给出的值参数优先（即使是空值），同时给出值参数和文件参数会直接报错。forwarder 侧对应 `--master-secret-file`。
- 登录失败按邮箱（15 分钟内 5 次）和来源地址（10 分钟内 40 次）限流，封禁期间返回 `429` 和 `Retry-After`；封禁期间的重试不再写审计表。公开写接口（`/v1/signin`、`/v1/signin/start`、`/v1/signin/poll`、`/v1/join`、`/v1/join/claim`、`/v1/devices/refresh`、`/v1/device/policy`）另有按来源地址的固定窗口限流，超限直接返回 `429`，请求不会进入处理器。
- `--trusted-proxy <cidr,...>` 声明反向代理：只有对端属于这些网段时 master 才读取 `X-Forwarded-For`（取最右侧的非代理地址）。不配置时该请求头被忽略，限流和审计都按对端地址归因——放在反代后面却不开这个参数，等于所有用户共用一个限流桶。
- master 起两个 HTTP 监听器：客户 API 走 `--public-addr`，私有控制台走 `--admin-addr`。两者端口必须不同，生产环境只把客户 API 放到 HTTPS 反向代理后面，控制台留在回环或私网。
- Docker 镜像内的 `remoteflash_master` 是启动 `dotnet /app/remoteflash_master.dll` 的包装脚本；部署用仓库根目录的 [Enterprise Compose](../../docker-compose.enterprise.yml) 或预编译镜像的 [Release Compose](../../docker-compose.release.yml)。

## 客户 API 与私有控制台

- 客户 API（`--public-addr`）：`GET /v1/meta`（无鉴权能力发现）、`POST /v1/signin/start`、`POST /v1/signin/poll`、`GET|POST /v1/signin`（本地或混合登录页）、`/v1/oidc/callback`（仅 IdP 重定向地址）、`GET /join`（说明页）、`POST /v1/join`、`POST /v1/join/claim`、`POST /v1/devices/refresh`、`POST /v1/device/policy`、`GET /v1/devices`、`DELETE /v1/devices/{deviceId}`、`POST /v2/devices/{deviceId}/session-grants`、`POST /v1/logout`、`GET /v1/me`。旧的注册、登录、登记码、领取、地址簿、设备票据和设备共享接口都不再存在，未知路径返回 `404`。
- 私有控制台（`--admin-addr`）：静态控制台页面，`/api/*`（状态、趋势、审计、解除绑定、转发服务排空、组织、注册链接、设备控制策略、会话租约）、`GET /api/ws`（管理员 WebSocket：连接后先收到 `hello`（状态、统计和最近审计），随后推送新增审计事件、状态变化和统计变化；浏览器用 `Sec-WebSocket-Protocol: rf-admin, rf-key.<base64url(管理密钥)>` 鉴权，也接受 `X-Admin-Key`/Bearer 头，校验同源浏览器 Origin，鉴权失败 401，非升级请求 400，公开监听器 404；断线时控制台自动退回 5 秒轮询并按 1/2/4/8/15 秒退避重连）和 `/v1/admin/*`（账号、套餐、计费管理）。`/api/trends?days=7|30|90` 返回 UTC 日桶：账号/设备按现有记录创建日累计、中继字节为已确认 `relay_bytes`、文件字节按批次开启日结算、登录失败/封禁计数持久化在 `rf_login_metrics`，字段语义在响应的 `semantics` 中逐项说明。部署管理员用 `X-Admin-Key` 调用；组织管理员用登录后的 bearer token 调用 `/admin/v1/orgs/*`。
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

## 企业身份认证

已有 PostgreSQL 多 schema 部署升级前，必须先停掉所有连接该部署的旧版 Master，再启动新版，避免跨版本并行写入。详见[数据库升级与恢复](../../docs/build-and-deploy.md#账号与组织)。

未接入身份提供商时，默认使用邮箱密码登录，关闭自助注册。在私网部署控制台的「账号」页创建首个组织管理员，再到「身份认证」配置登录方式。已有 OIDC 部署默认继续使用纯 OIDC。部署管理员可通过私网 `/deployment` 和管理密钥进入部署控制台。

| 模式 | 客户端打开的浏览器页面 |
|---|---|
| 本地 | Master 提供的本地登录页 |
| OIDC | 身份提供商的授权页 |
| 混合 | 用户选择本地登录或跳转 OIDC |

接入 OIDC 时，在 Compose 的 `--env-file` 指定的文件中增加以下配置，然后重新创建 master 容器。密钥仅机密客户端需要。直接启动 master 时也可使用这些变量，显式命令行参数优先。

```dotenv
REMOTEFLASH_OIDC_ISSUER=https://sso.example.com/realms/company
REMOTEFLASH_OIDC_CLIENT=remoteflash
REMOTEFLASH_OIDC_REDIRECT=https://api.example.com/v1/oidc/callback
REMOTEFLASH_OIDC_ADMIN_ORIGIN=https://admin.example.com
REMOTEFLASH_OIDC_SECRET=
```

在 IdP 登记相同的回调 URL，配置授权码流程和 PKCE。`REMOTEFLASH_OIDC_ADMIN_ORIGIN` 应为私网管理入口的 HTTPS 源，不带路径。数据库绑定 issuer 和 client ID，切换登录模式时保留这两项及其余提供商配置。混合模式下 OIDC 用户按 `sub` 识别，不按同名邮箱合并本地账号。

**首次绑定 IdP 会切换到纯 OIDC、关闭自助注册、清除账号邀请码，并撤销现有账号会话和租约。** 如果要保留本地登录，先确认部署管理密钥可用，再安排维护窗口接入 IdP。重启后从私网 `/deployment` 打开「身份认证」，选择「混合」并保存。已有本地账号只有在启用对应的登录方式后才能再次登录。

### 本地账号与注册

变更认证模式或登录方式后，已有账号会话及会话租约会撤销，用户需要重新登录。保存设置还会清空尚未完成的登录和验证码。请在维护窗口进行切换。

**备份时务必保留 `--account-dir` 中的 `account.ed25519`、`account.pub` 和对应数据库。** Master 从原始签名密钥派生独立的加密密钥，以 AES-256-GCM 保存认证配置，包括 SMTP 密码和短信令牌。恢复或迁移时请使用同一份原始密钥。无法验证已保存的配置或公私钥不匹配时，Master 会拒绝启动。若旧库既没有已加密的认证设置，又丢失了 `account.pub`，数据库无法验证所提供的私钥是否为原始密钥。请在升级前对照备份核实。OIDC 客户端密钥仍由环境变量提供，环境文件也需妥善保管。

在「账号」页创建账号或批量导入。邮箱作为账号标识，可另填用户名、国际格式手机号（例如 `+8613800138000`）。已有本地账号可在详情中补录或移除登录标识，变更会撤销该账号的会话。启用手机号或邮箱验证码前，先核实管理员录入的联系方式归属，特别是导入的旧账号。客户端显示的确认码用于确认本次登录，和邮件或短信中的一次性验证码分开使用。

停用账号会撤销该账号的登录会话、会话租约和所属设备的旧证书。重新启用后，旧证书仍然无效，设备需要获取新证书。同组织其他账号的设备证书不受影响。

- 批量导入时从表格粘贴无表头的六列，依次为 `email`、`username`、`phone`、`password`、`role`、`orgId`，列间用 Tab 分隔。可选列留空时保留分隔符。角色填 `admin` 或 `member`，组织 ID 填已有组织的 ID。每批最多 100 行，JSON 请求体不超过 64 KiB，任意一行失败整批回滚。
- 邮件通过支持 STARTTLS 的 SMTP 服务器发送，设置主机、端口（默认 587）、发件地址和认证信息。保存时留空密码或令牌会沿用原值。更换 SMTP 主机、端口、用户名或短信 URL 时需重新输入对应凭据。
- 短信网关须接受 HTTPS POST，请求体为 `{"phone":"+8613800138000","code":"123456"}`。配置令牌后，网关通过 `Authorization: Bearer <token>` 验证请求。网关应避免在日志中保存验证码和令牌。
- 验证码登录与密码找回共用邮件或短信开关。六位验证码三分钟内有效，最多尝试五次。对同一收件地址，在同一浏览器登录流程中重新发送相同用途的验证码后，旧码失效。
- Master 异步投递验证码。为保护账号隐私，网页不显示收件地址是否存在或网关投递结果。队列最多容纳 64 个待发送请求，等待超过一分钟的请求会被丢弃。重启服务会清空队列、验证码和待完成的登录，请从客户端重新发起登录。
- 自助注册可关闭、开放、限制为持有邀请码的用户或限制邮箱域名。开放前配置 SMTP 并指定加入的组织。注册用户验证邮箱后获得普通成员权限。域名用逗号分隔，按完整域名匹配。账号邀请码有效期 24 小时，仅可使用一次，不能用来登记受管主机。

### 私网认证管理 API

使用部署管理密钥 `X-Admin-Key`。以下写请求须带 `Content-Type: application/json`。请仅通过私网管理入口访问，不要对外代理这些路径。

| 方法和路径 | 用途 |
|---|---|
| `GET /api/auth-settings` | 读取认证设置和渠道配置状态，密码和令牌始终返回空串 |
| `POST /api/auth-settings` | 保存完整设置，可先读取当前值再修改。`oidcConfigured` 由部署配置决定 |
| `GET /api/orgs` | 获取可选组织的 `id` 和 `name` |
| `POST /api/auth-invites` | 提交 `orgId`，在邀请注册模式下获取 `code` 和以秒计的 `expiresIn` |
| `POST /api/auth-aliases` | 提交 `userId`、`username` 和 `phone`，空字符串清除相应标识 |
| `POST /api/auth-import` | 提交 `users` 数组，每项使用与批量导入列相同的字段名 |
| `POST /v1/admin/users/{userId}/role` | 将 `value` 设为 `admin` 或 `member` |

## Enterprise 接入测试

- master 要求 `--deployment-id`、`--public-addr`、`--admin-addr`（端口须与 `--public-addr` 不同）、`--account-dir`、转发密钥（`--forwarder-secret` 或 `--forwarder-secret-file`）、管理密钥（`--admin-key` 或 `--admin-key-file`）及一个数据库环境变量：`REMOTEFLASH_POSTGRES`（Npgsql 连接串）或 `REMOTEFLASH_SQLITE`（数据库文件路径）。不要把连接串或密钥写入命令行或日志。此模式不开放 AccessKey 接入。
- `--public-addr` 提供客户 API，应经 HTTPS 反向代理发布；`--admin-addr` 必须使用另一个端口，保持在回环或私网，绝不能从客户代理转发。使用单独的数据库；启动会自动建表并写入部署标记，并拒绝其他 deployment ID 或同库上的并行 master（PostgreSQL 用会话级 advisory lock，SQLite 用库文件旁的独占锁文件）。
- 新客户端从 `POST /v1/signin/start` 开始浏览器登录，并用 `POST /v1/signin/poll` 取回会话。Enterprise 不开放旧的 `/v1/login`、`/v1/oidc/start` 或 `/v1/oidc/poll`。`/v1/oidc/callback` 仅用作 IdP 重定向地址。
- OIDC 启动参数为 `--oidc-issuer`、`--oidc-client`、`--oidc-redirect` 和 `--oidc-admin-origin`，分别对应上面的四个非密钥环境变量。反向代理不得记录回调查询参数。仅本机测试允许使用 HTTP 回环 URI。
- 使用 `X-Admin-Key` 向私网 `POST /admin/v1/orgs` 提交 `name`、OIDC `subject`，及已有导入账号的 `member` ID 或新账号的 `email` 来初始化组织。组织管理员通过私网 API 添加成员、管理组与设备策略并查看审计。每个账号属于一个组织。本地或混合模式下，部署管理员可在控制台「账号」页添加本地账号，或用 `X-Admin-Key` 向 `POST /v1/admin/users` 提交 `email`、`password` 和可选 `role`、`username`、`phone`。首个账号会创建组织并成为组织管理员，之后的账号默认以 member 身份加入唯一的已有组织。
- Enterprise 发现和受管主机仅接受 v6 会话授权。已登录的客户端使用本次连接的 Ed25519 公钥调用 `POST /v2/devices/{deviceId}/session-grants`，在加密握手中提交授权及私钥持有证明。主机配置 `--server-mode enterprise --deployment-id <id> --issuer-key <key>`，并使用该组织的设备证书；不接受密码连接和旧的会话票据。旧票据即使已签发，也不能用于 Enterprise 发现。
- 受管会话最长租约为 30 秒。客户端用相同公钥和 `session_id` 续租；主机只在原加密路径上接受续租。管理员可调用 `POST /admin/v1/orgs/{orgId}/sessions/{sessionId}/revoke`，拒绝后续续租及发现。在线主机最迟于最后收到的租约到期时关闭会话；不依赖客户端主动断开。组织共享权限被撤销或降级时，受影响且不再匹配有效权限的租约在同一事务内持久标记撤销，立即恢复权限不会复活旧租约；仍由其他来源提供同一权限的租约不受影响，并按既有撤销通知和到期语义处理。
- 单元测试和中继端到端测试默认使用临时 SQLite 数据库。设置 `REMOTEFLASH_TEST_POSTGRES` 后，单元测试还会在 PostgreSQL 临时 schema 中运行，非 OIDC 的中继端到端测试则改用指定的 PostgreSQL 数据库；端到端测试使用不同部署 ID，运行时请为每个部署提供独立的空测试库或 schema。未配置时跳过 PostgreSQL 断线恢复用例。
- 文件严格准入由 `file_admission_e2e`（双模拟主机共享账号额度、签名拒绝和取消释放）和可选桌面用例 `file_admission_host_e2e`（真实受管主机 + FFI 控制端，覆盖接受、丢包重试、拒绝不写/不传、超时和取消）覆盖；`postgres_standby_e2e` 在配置 `REMOTEFLASH_TEST_POSTGRES` 与 `psql`（可用 `REMOTEFLASH_TEST_PSQL` 指定）时启动两个真实 master 进程验证 `--standby` 接管、状态保留和旧 leader 写入/健康检查 503。受管文件传输的准入还绑定规范化元数据契约（总大小、分片数、文件名、规范化目标目录或下载路径与起始分片），不同声明直接拒绝且不改动原文件、进度和额度；旧 master 失主后的发现/控制请求会被 Store 租约围栏拒绝，无法产生有效决定或写入。
- `enterprise_admission_e2e` 在有 OpenSSL 的 Linux 上额外启动本地 HTTPS 短信网关，覆盖浏览器发码、确认和客户端领取会话。临时证书仅供测试子进程使用，不修改系统信任库。
- `enterprise_oidc_e2e` 需要 OpenSSL 和本地端口 47826，Linux 的 `enterprise_session_grant_e2e` 另需 Xvfb 和 xauth。两者默认也使用临时 SQLite 数据库，可通过 `REMOTEFLASH_TEST_POSTGRES_OIDC` 指定专用 PostgreSQL 数据库。

## 对比 forwarder 转发吞吐

在仓库根目录运行以下命令，将旧版和新版可执行文件路径替换成同一构建配置的两个版本。脚本逐个启动本地 forwarder，通过测试密钥配对，预热后按接收端校验通过的有效载荷计算 MiB/s，输出每轮结果及中位数。请在独立测试机上运行，转发器会短暂监听随机端口。

```powershell
python tests/forwarder_throughput.py old.exe new.exe --sizes 1200 128 --mib 64 --rounds 5
python tests/forwarder_throughput.py old.exe new.exe --udp --sizes 1200 --mib 16 --rounds 5
```

TCP 使用单对连接连续发送约 64 KiB 的数据块，UDP 每次发送 128 包再接收校验。两种负载均走回环，结果包含测试程序和本机网络栈的开销。实际远程桌面还受编码速度、网络延迟和丢包影响。

## 套餐与资源策略

在私有控制台的「套餐管理」中创建套餐并分配给成员。默认套餐提供基础值，当前套餐、用户覆盖、设备覆盖依次生效。缺省项继承，数值 `null` 表示该层不限额；组织和全局硬限制优先，覆盖和临时加量不能突破。发起会话按登录账号检查主动额度，被控设备按所有者及设备策略检查接入和画质权益。音频开关是预留字段，尚未接入媒体通路。

预约分配在指定时间生效，此前仍按当前订阅计算；有起止时间的规则只在有效期内生效。`expiresAt` 表示订阅到期时间，`nextChangeAt` 表示策略下一次可能变化的最早时间，授权截止不能晚于该时间。删除仍被引用的套餐时，指定替代套餐迁移当前及预约订阅，并检查到期回退设置。

| 接口 | 用途与凭据 |
|---|---|
| `GET /v1/admin/plans` | 部署管理员读取套餐、历史版本、订阅和覆盖配置 |
| `POST /v1/admin/plans` | 部署管理员以 JSON 提交 `save`、`delete`、`rollback`、`assign`、`override`、`pause`、`resume`、`extend` 或 `bonus` |
| `GET /v1/admin/resources?userId=…&deviceId=…` | 部署管理员核对指定成员和设备的策略、用量与回执 |
| `GET /v1/account/entitlements` | 成员使用本人登录凭据读取 `resourcePolicy` 和 `usage` |
| `POST /v1/device/policy` | 设备使用自身登记凭据读取控制策略和设备生效权益 |
| `POST /v2/session-grants/{sessionId}/release` | 发起会话的登录账号提交 `{}` 释放自己的并发名额。重复提交安全，意外断网时由租约超时回收 |

管理接口使用 `X-Admin-Key`。例如，向 `/v1/admin/plans` 发送以下 JSON 创建套餐，限制中继画质和设备数。码率使用十进制 kbit/s，文件大小和流量使用字节，时间点使用 Unix 秒。

```json
{
  "action": "save",
  "plan": {
    "id": "studio",
    "name": "设计组",
    "enabled": true,
    "revision": 0,
    "limits": { "relayVideoKbps": 35500, "sessionKbps": null, "relayFps": 87, "maxDevices": 8 }
  }
}
```

再次编辑时使用查询到的当前 `revision`。分配时提交 `{"action":"assign","planId":"studio","userIds":["成员 ID"]}`。套餐发布版本只在同一套餐内比较。主机回执对应签名策略的设备序列号，管理接口以字符串 `serial` 返回，避免浏览器丢失 64 位整数精度。升级步骤见[部署文档](../../docs/build-and-deploy.md#升级到动态资源策略)。

示例中显式清除了单会话总带宽上限 `sessionKbps`，否则默认套餐中的 2000 kbit/s 仍会限制中继视频。`relayVideoKbps` 只约束视频，`sessionKbps` 则包含文件和协议流量。账号及组织共享池还可能进一步降低实际速度。

**计量口径**：会话时长按授权租约预留，重叠的续期时段不会重复预留；提前结束释放并发名额。中继流量按设备所有者统计，未结算的预留量会影响可用额度。节点失联或 Master 崩溃后按未结预留量保守结算，可能高于实际转发量。文件传输按账号跨设备汇总：每次文件上传/下载是一个有 16 字节批次 ID 的批次，生命周期为 `open(0) → active(1) → completed(2) / cancelled(3) / failed(4)`；`open` 上报声明字节数并在所有该账号设备共享的日/月额度中预占，超过 `maxFileBytes`、`maxBatchBytes`、`dailyFileBytes`、`monthlyFileBytes`（含组织硬上限）的批次被拒绝；`active` 只接受单调递增的累计字节，重复上报与断线重试幂等；完成、取消或失败释放未传部分，已传字节记入批次开启的 UTC 日和对应账号用量。主机通过签名的 `FileBatchReport`（TFR3 类型 63，120 字节：设备 9、批次 16、方向、状态、声明字节、累计字节、时间戳、主机 Ed25519 签名）上报，主机本地仍按签名 `ResourcePolicy` 限速和限制单机额度。Master 对每份合法报告返回由部署签发密钥签名的 `FileBatchReply`（TFR3 类型 64，121 字节：设备 9、批次 16、方向、决定、原因、声明字节、报告时间戳、签发时间戳、Ed25519 签名），绑定设备、批次、方向和声明字节并带新鲜时间窗。受管主机在发送上传元数据回执、创建/截断上传文件或返回下载元数据/数据前，必须收到匹配批次的可信接受回执；报告和回执经 300 ms 重试、5 s 超时，丢包时重试同一批次，明确拒绝或超时后向控制端返回可靠的 `FileResult`/`FileGetMeta` 失败而不落盘或发数据，取消待决准入会终止批次并释放可能的预占。所有计量行与 `rf_billing_meter` 在同一数据库事务内更新。

### 计费与本地结算边界

仓库没有内置支付供应商或业务默认价格，Master 不会编造货币或金额，也不会发起真实扣款。部署管理员先通过私网 `POST /v1/admin/billing/rates` 明确配置价格表：`currency` 为三位大写 ISO 货币代码（存储时规范为大写），`plans` 为各套餐的整数微单位单价 `dailySubscriptionMicros`（每订阅日）、`sessionSecondMicros`（每秒）、`relayByteMicros`（每中继字节）、`fileByteMicros`（每文件字节）。1 个货币单位 = 1,000,000 微单位，所有金额用 `long` 整数微单位精确计算并检查溢出，响应同时返回 `amountMicros` 和六位小数格式化的 `amount`。

- 计量归属：`rf_billing_meter` 按 `(actor, org, day, plan_id)` 记录计费发生时的有效套餐；`rf_billing_subscription_days` 由 Master 每日记录每个启用账号当日生效套餐（`dailySubscriptionMicros` 按天计），历史日不补造价格。
- 账单：`POST /v1/admin/billing/statements` 提交 `{userId, periodStart, periodEnd}`。周期必须是整 UTC 日的半开区间 `[periodStart, periodEnd)`，最长 366 天，且只包含已结束的 UTC 日；同一账号同一周期重复生成返回同一张不可变账单，并发请求由账号资源锁和数据库唯一索引串行化，价格表之后修改不重算旧账单。缺少价格表或套餐单价返回 `409 billing_not_configured` / `billing_rate_missing`，不会按 0 或猜测币种落账。
- 查询：`GET /v1/admin/billing/rates`、`GET /v1/admin/billing/statements?userId=…`；成员可用登录凭据读取自己的 `GET /v1/account/billing`。
- 本地结算：`POST /v1/admin/billing/statements/{id}/settle` 记录外部已核验的收款引用 `{externalRef, currency, amountMicros}`。币种或金额不符、已用过的外部引用、已结算但引用不同均返回 409；相同引用/金额/币种重复提交幂等返回同一结算时间。`POST /v1/admin/billing/statements/{id}/void` 只允许作废未结算账单。
- 生产接入条件（未包含在仓库内）：真实支付供应商的商户号/密钥/Webhook 验签与重放保护、对账任务、退款/拒付/税费与发票合规、结算外呼的幂等键和重试队列、权限审批与审计归档；接入时应把供应商确认的扣款结果转换为上述本地结算调用，不要在本仓库保存真实商户密钥或直接发起扣款。

## Enterprise 注册链接与设备控制策略

- 注册链接由组织管理员签发，形如 `https://<public-origin>/join#<token>`。token 在 URL fragment 里，反向代理和服务器日志都看不到；数据库只存它的 SHA-256，链接本身只在签发时返回一次。链接可限制使用次数和有效期，随时可撤销；创建者离开组织或被停用后链接不再解析。
- `--public-origin` 是控制端调用的客户 API HTTPS origin（不带路径，回环允许 http），`--public-relay` 是主机和控制端登记、查找用的中继端点（默认取 origin 主机加 `--port`）。两者都是可选启动参数：升级的部署照常启动，只在签发注册链接时返回 `409 public_origin_missing`。`/v1/meta` 同时下发 `relay` 和 `account_origin`。
- 公开端点（客户 API 监听器）：`GET /join` 是不含 token 的说明页；`POST /v1/join` 读链接授权的内容而不消耗次数；`POST /v1/join/claim` 用 `token` 加主机公钥登记本机，返回设备 ID、设备证书、刷新凭据和控制策略；`POST /v1/device/policy` 用设备自身凭据（`device_id`、`refresh_token`、主机公钥）读策略，凭据无效返回 `401 bad_device_credential`。
- **`allow_control` 只控制本机能否发起远程控制，不授予目标设备的访问权。** 发起人还须登录、获得组织对目标设备的授权，并满足双方套餐权限及配额要求。注册链接不携带控制策略；主机在 `POST /v1/join/claim` 中上报初始值，服务器保存并回显，组织管理员之后可修改。
- 管理端点：组织管理员用私网 `POST|GET /admin/v1/orgs/{orgId}/join-links`、`POST /admin/v1/orgs/{orgId}/join-links/{linkId}/revoke`、`PUT /admin/v1/orgs/{orgId}/devices/{deviceId}/control`；未配置 OIDC 的部署由部署管理员用 `X-Admin-Key` 调 `GET /api/orgs`、`GET|POST /api/join-links`、`POST /api/join-links/revoke`、`POST /api/devices/control`。控制台的「注册链接」页签和 Enterprise 控制台的 Registration links 面板走同一组接口。
- 设备控制策略存储在 `enterprise_device_control`。旧设备没有策略行时仅此开关默认开启。控制端在会话期间每分钟用设备凭据重读策略，撤销后会结束正在进行的出站会话。

## 多转发服务调度

- 单个 Master 统一管理多台 Forwarder 和共享额度，不支持多个 Master 同时运行。forwarder 每 5 秒通过 UDP 和 TCP 发送 Hello。两种传输均要求 51 字节签名前缀和强制签名扩展 v2（额度控制能力、活跃配对数、区域），缺少密钥、仅有前缀、v1 或任一验签失败都不能注册。企业版 Bind 的 MAC 输入为 ASCII `RF-credit-v2:` 后接 16 字节 token，旧版验签不通过。升级前请停用旧转发进程，尤其不能保留无密钥节点；同步升级 master 和所有 forwarder，使用同一转发密钥。独立模式不变。
- forwarder 用 `--region NAME`（字母、数字、`.`、`_`、`-`，最长 32 字节）声明区域；master 用 `--regions sh=10.0.0.0/8,bj=192.168.0.0/16` 把主机和客户端的来源地址映射到区域（最长前缀优先）。查找时只在 12 秒内有心跳且未排空的节点中选择：与主机、客户端区域都匹配的优先，其次负载最低，并列时轮询。
- 控制台“中继”页列出每个节点的区域、状态、活跃连接和心跳，“排空”后已有会话继续转发、新配对不再分配，排空状态写入数据库并在重启后保留；Enterprise 模式下同页列出所有组织的活跃会话租约，可一键撤销。管理接口为 `POST /api/forwarders/drain`（`{"endpoint":"ip:port","draining":true}`）、`GET /api/sessions` 和 `POST /api/sessions/revoke`；组织管理员可用 `GET /admin/v1/orgs/{orgId}/sessions`。OIDC 模式下部署控制台在私网 `/deployment`。

## 数据

- 所有状态都在一个关系数据库里：设备 ID 绑定、组织、账号、设备证书、会话授权和审计事件。持久层是 EF Core，两个后端共用 `Database.cs` 里的同一个模型；启动时在空库上自动建表，同一数据库只允许一个 master 写入。
- **升级前先备份数据库和签名密钥。** 带有效部署标记的 EF Core v1/v2 库可在启动时自动迁移到 v3，保留成员和设备归属。设备证书仍为 v2。更早的手写 SQL 库或缺少部署标记的非空库不支持直接升级，请保留原库，在独立空库中验证数据转换方案。
- `enterprise_session_leases` 新增 `billed_until`（已计费的最远签发期限）、`host_active`（曾激活）和 `host_ended`（确认终止）。旧租约按已激活、未终止处理，计费期限从 `expires` 回填。数据库结构 v4 另增 `rf_leader_lease`、`rf_login_metrics`、`rf_file_batches`、`rf_billing_meter`、`rf_billing_subscription_days`、`rf_billing_statements`、`rf_billing_config` 及 `rf_resource_usage.file_bytes/file_reserved`。PostgreSQL 若分离建表与运行账号，由有权建表和修改租约表的角色先执行[升级 SQL](../../docs/build-and-deploy.md#账号与组织)，运行账号须有新表读写权限和更新部署版本的权限；完整 v4 重开无需 DDL 权限。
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
