# remoteflash 构建与部署参考

本页面向从源码构建、部署中继或维护发布的读者。安装与日常使用请看[用户指南](../README.md)。以下命令均从仓库根目录执行，另有说明的除外。

## 架构与平台

- **Windows / macOS / Linux / Android 控制中心**（`avalonia/`）是统一的 Avalonia 12 + .NET 11 客户端：桌面端和 Android 共用一套 C# UI，分「设备」「共享本机」「设置」三个页面，会话在控制中心窗口内打开，共享主机在断开后继续运行。
- **Windows 共享主机**（`host/`）使用 DXGI 采集，使用 AMF 或 NVENC 编码 HEVC/H.264，AV1 优先硬件、否则回退 FFmpeg libaom，VP9 使用 FFmpeg libvpx（AV1/VP9 首版仅 8-bit 4:2:0）。Windows 控制端使用 D3D11VA/FFmpeg 解码，macOS 控制端使用 FFmpeg/VideoToolbox 解码，Android 控制端使用 MediaCodec 解码（Android 目前不声明 AV1/VP9 能力）。构建和运行见 [avalonia/README.md](../avalonia/README.md)。
- **Linux 共享主机和控制端**目前只支持 X11：主机用 XShm + XDamage 采集，XTest 注入输入，X11 `CLIPBOARD` 同步文本，XFixes 上报光标，FFmpeg 编码（依次尝试 NVENC、VAAPI、libx264/libx265/libaom/libvpx）；控制端用 FFmpeg 解码（先试 VAAPI，失败回退软解），画面画进 X11 子窗口。Wayland 会话尚未支持，见 [TODO.md](../TODO.md)。
- **中继**由 `remoteflash_master`（.NET 11，`relay/master/`）负责发现、注册、配对和管理控制台，`remoteflash_forwarder`（C++，`relay/forwarder/`）转发会话流量。可以部署多个转发服务，master 在可用转发服务之间轮询分配新配对。Windows、macOS、Linux 和 Android 控制端共用 `core/` 和 `session/` 的协议及会话代码。
- **账号控制面**属于企业 master：账号、设备证书、设备列表、组织策略和会话授权都由它提供，master 在转发路径上只离线验证 ed25519 签名。master 没有独立的账号服务模式，也不接受外部签发的账号公钥；只要转发、不需要账号的部署用独立 Forwarder（访问密钥）即可。

## 部署中继

### 独立 Forward（不运行 Master）

在服务器上准备一个由随机数生成的访问密钥文件，不要将密钥提交到仓库。用源代码模板启动独立镜像：

```sh
umask 077
openssl rand -hex 32 > "$HOME/remoteflash-forward.key"
export REMOTEFLASH_FORWARD_KEY_FILE="$HOME/remoteflash-forward.key"
export REMOTEFLASH_PUBLIC_IP=203.0.113.10
docker compose -f docker-compose.forward.yml up -d --build
```

向主机和控制端提供实际的公开 IPv4 或解析到它的域名、端口 47811 和访问密钥；默认分享链接只含地址，例如 `remoteflash://forward?host=forward.example.com&port=47811`。防火墙需放行 47811/TCP、47811/UDP 和 47813/UDP。若配置 `REMOTEFLASH_FORWARD_PORT`，须同时将 `REMOTEFLASH_FORWARD_NAT_PORT` 设为外部端口加 2（默认 47811 与 47813 就是这个关系）；两个 UDP 端口也需要正确映射。此模式没有 8081 或 HTTP 服务。需要禁止披露打洞地址时，在命令中附加 `--relay-only`。

备份绑定卷（仅存 ID 和主机公钥）及密钥文件；重启不会保留在线状态或配对。需移除绑定时停止服务，以相同状态卷离线运行 `remoteflash_forwarder --standalone --state-file /data/device-bindings --forget-id 123456789`。控制端已保存的指纹不会因此删除。切换旧的 keyed 集群时应另开端口并逐台注册、独立核对公钥指纹。

### Enterprise 部署（一个 Master，多个 Forwarder）

在装有 Docker Compose v2 的服务器上，从仓库根目录运行。此模板从当前源码构建一个 Master、两个 Forwarder 所用的中继镜像，并启动专用 PostgreSQL；不要扩容 Master。

```sh
umask 077
cp -n .env.enterprise.example "$HOME/.remoteflash-enterprise.env"
chmod 600 "$HOME/.remoteflash-enterprise.env"
# 编辑此文件：设置部署 ID、实际 IPv4、客户 API 的 HTTPS 地址，并生成两个密钥文件和一个数据库密码（各运行一次 openssl rand -hex 32）。
docker compose --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.enterprise.yml config --quiet
docker compose --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.enterprise.yml up -d --build
curl --fail --retry 10 --retry-connrefused http://127.0.0.1:8080/healthz
```

`REMOTEFLASH_PUBLIC_IP` 必须是控制端和共享主机都能访问的 IPv4；仅本机验证时保留 `127.0.0.1`。对客户端放行 Master 的 47810/TCP+UDP、47812/UDP（NAT 探测）及 Forwarder 的 47811/TCP+UDP、47813/TCP+UDP。此模板与独立 Forward 的默认端口有冲突，请勿在同一服务器上用默认配置同时启动。

节点间也必须放行 UDP。Forwarder 向 Master 的 47810/UDP 发送 Hello 和额度报告，Master 的回复须能返回 Forwarder 发报的 UDP 端口，同时保留 TCP Hello 连接。跨机防火墙、容器网络和 NAT 应允许这条双向 UDP 通信；即使客户端使用 TCP-only 转发，节点间仍依赖 UDP 登记与额度续期。

- **客户 API：**服务器回环 `127.0.0.1:8080`。在服务器上用 HTTPS 反向代理公开此端口（例如将 `https://relay.example.com` 转发到 `http://127.0.0.1:8080`），不要代理管理端口。把 `REMOTEFLASH_PUBLIC_ORIGIN` 设为这个 HTTPS 地址（不带路径）；`REMOTEFLASH_PUBLIC_RELAY` 默认取同一主机加 Master 的 47810，中继域名与 API 域名不同时再单独设置。两者都以 `--public-origin` / `--public-relay` 传给 Master，缺省时 Master 照常启动，只是签发注册链接会返回 `409 public_origin_missing`。
- **注册链接：**在控制台「注册链接」页签选组织、填备注、设使用次数和有效天数，生成后把整条链接发给用户。用户在公司电脑上打开「设置 → 加入服务器 → 企业服务」，粘贴整条链接即可：中继端点、账号地址、部署 ID 和 issuer key 全部由服务器下发，不需要再手填中继。**这台电脑能不能远程别的电脑由它自己的设置决定**：主机在登记时把该开关报给服务器，服务器写成这台设备的初始控制策略；组织管理员之后仍可在控制台按设备改写，客户端在会话期间每分钟重读一次，撤销后会结束正在进行的出站会话。链接可随时撤销。
- **控制台：**服务器回环 `http://127.0.0.1:8081`，远程管理可用 `ssh -L 8081:127.0.0.1:8081 user@relay.example.com`。用 `REMOTEFLASH_ADMIN_KEY` 登录，确认 Forwarder 列表中出现 `<IPv4>:47811` 和 `<IPv4>:47813`（每个节点各有 UDP 和 TCP 登记），再在「账号」页创建首个账号；首个账号成为组织管理员。默认是密码登录，无需 IdP。
- **增加 Forwarder：**复制模板中的 `forwarder2` 服务并改名，把 `--advertise-port` 和两条端口映射的主机侧端口都改为同一个未占用的端口（例如 47814），容器侧保持 47811。放行该端口的 TCP 和 UDP，再次运行 `up -d --build`。
- **备份和恢复**需同时保留 `postgres-data`（数据库）、`master-data`（含 `/data/account/account.ed25519`）和环境文件，并保持部署 ID 不变。认证配置使用从原始签名密钥派生的密钥加密。只恢复数据库或重新生成签名密钥会导致已保存的配置无法解密，Master 将拒绝启动。请限制备份的访问权限。停止时不要用 `down -v`，它会删除数据卷。

在部署控制台的「身份认证」页选择登录方式、设置邮件和短信投递渠道及自助注册策略。OIDC 或混合登录需要先在 Master 配置身份提供商，见 [企业身份认证](../relay/master/README.md#企业身份认证)。

### 管理控制台

master 启动后自带管理控制台，监听在私有地址 `--admin-addr` 上。企业模式的启动项一个都不能少：

```bash
# 本地直接运行：数据库由环境变量提供，二选一
#   REMOTEFLASH_POSTGRES=Npgsql 连接串（PostgreSQL）
#   REMOTEFLASH_SQLITE=数据库文件路径（SQLite，无需数据库服务）
dotnet run --project relay/master -- \
  --deployment-id local-dev \
  --public-addr 127.0.0.1:8080 \
  --admin-addr 127.0.0.1:8081 \
  --account-dir ./data/account \
  --forwarder-secret-file ./forwarder_secret \
  --admin-key-file ./admin_key

# Compose 部署时浏览器访问（或通过 SSH 隧道）
http://127.0.0.1:8081/
```

`--public-addr` 和 `--admin-addr` 必须用不同端口：前者是给客户 API 的，要经 HTTPS 反向代理发布；后者是私有控制台，留在回环或私网，绝不能从客户代理转发。`--admin-addr` 不是回环地址时必须提供 `--admin-key`（或 `--admin-key-file`）。缺少 `--deployment-id`、`--account-dir`、转发密钥、管理密钥或数据库环境变量时 master 直接退出；同时设置 `REMOTEFLASH_POSTGRES` 和 `REMOTEFLASH_SQLITE` 也直接退出；未知参数同样直接退出。

控制台提供概览（运行时间、在线主机、可用转发服务、累计配对、ID 绑定数量、健康检查）、趋势（账号/设备增长、日/月中继与文件流量、登录失败与封禁，UTC 日桶和口径说明）、中继（主机和转发服务列表、心跳、身份指纹、解除绑定、排空、活跃会话租约）、账号（用户和设备、停用账号、删除设备）、套餐与计费（自定义权益、分配和覆盖规则、价格表、不可变账单与本地结算记录）、注册链接和审计（登录成功/失败、登录封禁、管理员操作，关键事件同时写入 master 进程日志）。状态、审计和统计经私有监听器的管理员 WebSocket `/api/ws` 推送（浏览器用 `rf-admin` 与 `rf-key.<base64url 管理密钥>` 子协议鉴权，同源检查；断线退回 5 秒轮询并自动退避重连）。计费价格、结算和支付供应商接入边界见 [master README](../relay/master/README.md#计费与本地结算边界)。

登录失败按邮箱（15 分钟内 5 次）和来源地址（10 分钟内 40 次）在 master 内限速，封禁期间返回 `429` 和 `Retry-After`。管理密钥只保存在浏览器 localStorage，接口使用 `Authorization: Bearer`，脚本可以用 `X-Admin-Key`。生产环境建议把控制台继续绑在 `127.0.0.1`，通过 SSH 隧道或带认证的反向代理访问。

### 账号与组织

账号控制面是企业 master 的一部分，没有单独的账号服务，也没有开放中继或访问密钥模式。`--account-dir` 指向的目录保存账号签名密钥：`account.ed25519`（32 字节私钥 seed，权限 0600）和 `account.pub`（对应的 base64 公钥）。用户、设备、组织、控制策略、会话授权、撤销时间点、文件传输批次、计费计量/账单和审计都在 PostgreSQL 或 SQLite 里；启动时在空库上自动建表并写入部署标记。同一数据库同一时刻只允许一个 master 写入：默认第二个实例拒绝启动；加 `--standby` 时第二个实例阻塞等待部署锁（PostgreSQL 会话级 advisory lock，推荐多主机共享数据库；SQLite 使用数据库旁独占锁文件，只适用于同一共享文件系统），取得锁后重新从数据库加载账号、套餐、资源用量和计费状态再启动监听器。`rf_leader_lease` 记录当前 leader 所有者和代次，写事务会锁住并核对这一行，旧 leader 即使原锁连接断开也不能再提交写入（抛出 `LeaderLostException`，健康检查 503），只能重启后作为备实例重新竞争。切换前确认各实例共享同一个 PostgreSQL 数据库/模式，且备实例的 `--account-dir` 与主实例一致；`--forget-id` 等一次性命令不能在持有部署锁的实例旁并行执行。

升级前先备份数据库并确认部署版本。自动迁移适用于带有效部署标记的 EF Core v1、v2 库。更早的非 EF Core 库或缺少部署标记的非空库无法直接升级，请保留原库并在独立空库中验证数据转换方案。

EF Core v1/v2 部署启动时迁移至数据库结构 v4，补建缺失的 `auth_entries`、`plan_entries`、`rf_resource_usage`（新增 `file_bytes`、`file_reserved`）、`rf_resource_deliveries`、`rf_leader_lease`、`rf_login_metrics`、`rf_file_batches`、`rf_billing_meter`、`rf_billing_subscription_days`、`rf_billing_statements` 和 `rf_billing_config` 表，保留成员及设备归属。设备证书仍为 v2。`enterprise_session_leases` 新增 `billed_until`（已计费的最远签发期限）、`host_active`（主机曾确认激活）、`host_ended`（主机确认终止）。旧租约以 `expires` 初始化计费期限，按已激活、未确认终止处理，避免提前复用名额。

**旧版 Master 不读取新版认证策略**，直接回退镜像可能重新开放已禁用的登录方式。需要回滚时，先停止对外提供服务，恢复与目标版本匹配的数据库、签名密钥和环境配置，核对登录方式及账号权限后再恢复访问。回滚到备份会丢失备份后发生的账号和策略变更。

### 升级到动态资源策略

企业部署需要同时升级 Master、全部 Forwarder、主机和控制端。安排维护窗口，停止新连接并停止全部旧 Master 和 Forwarder，再备份数据库、`--account-dir` 及各主机状态目录中的 `account.cert`、`identity.key`、`account.id`、`account.refresh`。确认数据库卷、签名卷、部署 ID 和密钥文件均沿用原部署，不能通过重新生成密钥或启动第二套栈完成升级。独立 Forward 和未加入企业的 IP 直连无需设备证书。

1. 使用原数据库和原签名密钥启动新版 Master，核对组织、成员、设备归属和默认套餐，再启动配套的 Forwarder。
2. 升级主机和控制端。Windows 安装包沿用原安装范围和服务选项；手动升级服务模式时，先停止旧服务进程，再将 `remoteflash_host.exe` 和 `remoteflash_service.exe` 同时替换为同一版本，不能只替换主机程序，否则旧服务可能拒绝新证书。随后在原设备上用已保存的刷新凭据获取 v2 证书。新版证书为 138 字节，签名覆盖前 74 字节，已移除码率字段。旧证书不能用于新版注册。刷新不会改变设备 ID，切勿为升级而删除原设备记录或重置主机密钥。
3. 启动共享，检查受管设备注册和资源策略同步。选择测试账号调整视频上限，分别用直连和中继核对实际画质、权限及用量，再恢复业务流量。

此后修改套餐无需重新签发设备证书。回滚时先停止全部新版节点，恢复与目标版本匹配的数据库、签名密钥和程序。Windows 手动回滚同样须成套恢复 `remoteflash_host.exe` 和 `remoteflash_service.exe`，使用安装包时沿用原安装范围和服务选项。受管设备须恢复相匹配的备份证书，或用原刷新凭据向回滚后的 Master 重新申请该版本证书，核验后再复流。

若 PostgreSQL 的建表和运行账号分开管理，请先核对已有表结构，再用具备目标 schema 的 `CREATE` 权限和租约表所有者权限的迁移角色执行下列 SQL。给 Master 运行角色授予该 schema 的 `USAGE` 和新表的 `SELECT`、`INSERT`、`UPDATE`、`DELETE` 权限，保留租约表的读写权限及 `remoteflash_deployment` 的 `UPDATE` 权限。首次启动由 Master 校验并更新部署版本，勿提前手改版本号。结构完整后，重开 v4 不要求运行角色有 DDL 权限。

**PostgreSQL 多 schema 部署升级前，必须先停止所有旧版 Master，再启动新版。** 旧版按连接默认的 `current_schema()` 加锁。不同连接的 `search_path` 可能不同，旧进程仍有可能覆盖已撤销的会话。请勿对同一数据库做新旧 Master 重叠运行的滚动升级。升级完成后再使用 `--standby` 启动备实例，并确认备实例与主实例使用完全相同的连接串、部署 ID、签名密钥和管理密钥。

如果 `search_path` 包含多个 schema，Master 会定位 `remoteflash_deployment` 所在的 schema，并使用该 schema 访问部署数据。新版在启动和重连时同时申请默认 schema 和实际部署 schema 的锁。若同一数据库中有多个独立部署，请把各自的部署 schema 放在对应连接的搜索路径首位，避免争用同一把默认锁。可用运行账号执行以下查询，确认部署表所在位置。

```sql
SELECT n.nspname
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.oid = to_regclass('remoteflash_deployment');
```

建表前请将数据库管理连接的 `search_path` 设为查询返回的 schema，避免同名表遮蔽已有配置。

```sql
CREATE TABLE IF NOT EXISTS auth_entries (
    entry_key text PRIMARY KEY,
    entry_value text NOT NULL,
    expires bigint NOT NULL
);
CREATE TABLE IF NOT EXISTS plan_entries (
    entry_key text PRIMARY KEY, entry_value text NOT NULL
);
CREATE TABLE IF NOT EXISTS rf_resource_usage (
    actor text NOT NULL, org text NOT NULL, day bigint NOT NULL,
    seconds_used bigint NOT NULL, relay_bytes bigint NOT NULL, reserved bigint NOT NULL,
    file_bytes bigint NOT NULL DEFAULT 0, file_reserved bigint NOT NULL DEFAULT 0,
    PRIMARY KEY (actor, org, day)
);
CREATE TABLE IF NOT EXISTS rf_resource_deliveries (
    device text PRIMARY KEY, owner text NOT NULL, revision bigint NOT NULL,
    sent bigint NOT NULL, ack bigint, status integer
);
CREATE TABLE IF NOT EXISTS rf_leader_lease (
    singleton boolean NOT NULL PRIMARY KEY CHECK (singleton),
    owner text NOT NULL, epoch bigint NOT NULL
);
CREATE TABLE IF NOT EXISTS rf_login_metrics (
    day bigint NOT NULL PRIMARY KEY, failures bigint NOT NULL, blocks bigint NOT NULL
);
CREATE TABLE IF NOT EXISTS rf_file_batches (
    id text NOT NULL PRIMARY KEY, device text NOT NULL, owner text NOT NULL, org text NOT NULL,
    direction integer NOT NULL, state integer NOT NULL, declared bigint NOT NULL,
    bytes bigint NOT NULL, opened bigint NOT NULL, updated bigint NOT NULL, closed bigint
);
CREATE INDEX IF NOT EXISTS rf_file_batches_device ON rf_file_batches(device, state);
CREATE TABLE IF NOT EXISTS rf_billing_meter (
    actor text NOT NULL, org text NOT NULL, day bigint NOT NULL, plan_id text NOT NULL,
    seconds bigint NOT NULL, relay_bytes bigint NOT NULL, file_bytes bigint NOT NULL,
    PRIMARY KEY (actor, org, day, plan_id)
);
CREATE TABLE IF NOT EXISTS rf_billing_subscription_days (
    user_id text NOT NULL, day bigint NOT NULL, plan_id text NOT NULL, PRIMARY KEY (user_id, day)
);
CREATE TABLE IF NOT EXISTS rf_billing_statements (
    id text NOT NULL PRIMARY KEY, user_id text NOT NULL, org text NOT NULL,
    period_start bigint NOT NULL, period_end bigint NOT NULL, currency text NOT NULL,
    amount_micros bigint NOT NULL, status text NOT NULL, external_ref text,
    settled_at bigint, created_at bigint NOT NULL, lines_json text NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS rf_billing_statements_period
    ON rf_billing_statements(user_id, period_start, period_end);
CREATE UNIQUE INDEX IF NOT EXISTS rf_billing_statements_external
    ON rf_billing_statements(currency, external_ref);
CREATE TABLE IF NOT EXISTS rf_billing_config (
    singleton boolean NOT NULL PRIMARY KEY CHECK (singleton), json text NOT NULL
);
-- 仅对缺失的列执行回填，保留已记录的最远期限和主机状态。
BEGIN;
ALTER TABLE enterprise_session_leases
    ADD COLUMN IF NOT EXISTS billed_until bigint,
    ADD COLUMN IF NOT EXISTS host_active boolean,
    ADD COLUMN IF NOT EXISTS host_ended boolean;
ALTER TABLE rf_resource_usage
    ADD COLUMN IF NOT EXISTS file_bytes bigint NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS file_reserved bigint NOT NULL DEFAULT 0;
UPDATE enterprise_session_leases SET billed_until=expires WHERE billed_until IS NULL;
UPDATE enterprise_session_leases SET host_active=true WHERE host_active IS NULL;
UPDATE enterprise_session_leases SET host_ended=false WHERE host_ended IS NULL;
ALTER TABLE enterprise_session_leases
    ALTER COLUMN billed_until SET NOT NULL, ALTER COLUMN billed_until SET DEFAULT 0,
    ALTER COLUMN host_active SET NOT NULL, ALTER COLUMN host_active SET DEFAULT false,
    ALTER COLUMN host_ended SET NOT NULL, ALTER COLUMN host_ended SET DEFAULT false;
COMMIT;
```

客户 API（`--public-addr`）提供 `GET /v1/meta`（无鉴权能力发现）、`POST /v1/signin/start`、`POST /v1/signin/poll`、`GET|POST /v1/signin`（本地或混合登录页）、`/v1/oidc/callback`（仅 IdP 重定向地址）、`GET /join`、`POST /v1/join`、`POST /v1/join/claim`、`POST /v1/devices/refresh`、`POST /v1/device/policy`、`GET /v1/account/entitlements`、`GET /v1/account/billing`、`GET /v1/devices`、`DELETE /v1/devices/{deviceId}`、`POST /v2/devices/{deviceId}/session-grants`、`POST /v2/session-grants/{sessionId}/release`、`POST /v1/logout` 和 `GET /v1/me`。旧的注册、登录、登记码、领取、地址簿、设备票据和设备共享接口都已移除。

新客户端从 `POST /v1/signin/start` 开始浏览器登录。纯 OIDC 模式直接跳到 IdP，混合模式可在 Master 登录页选择本地认证或 OIDC。完成认证并输入客户端显示的确认码后，客户端用 `POST /v1/signin/poll` 取回会话。登录用户可通过 `GET /v1/account/entitlements` 查询套餐、生效权益、来源和用量。已登记设备另用设备凭据调用 `POST /v1/device/policy` 查询本机策略。控制中心在启动、登录和定时刷新时更新对应信息。

受管主机靠注册链接登记。Master 在注册和权益变更时下发签名策略 `RFP1`，有效期最长 45 秒。主机回执后，可在控制台检查设备下发状态。在活跃会话中修改设备覆盖规则，控制端应通过 `MediaInfo` 和 `AllowUpdate` 收到新的画质与权限限制。清除覆盖后应恢复继承值，无需重启共享或重发证书。

连接时控制端用本次连接的 Ed25519 公钥调用 `POST /v2/devices/{deviceId}/session-grants`。v6 RFSG 授权仍为 271 字节，租约最长 30 秒，续租沿用相同公钥和 `session_id`。切换到新路径时必须针对新握手重新签署 `ManagedOpen`，保持原会话 nonce、JTI、发起人、控制端公钥和权限。主机核对租约与目标路径策略后才接管。企业 LAN 和 P2P 直达路径同样需要授权，普通密码或 IP 直连无法绕过受管主机的校验。

正常断开、取消或取得票据后启动失败时，控制端使用原签发身份向原 Master 发送 `POST /v2/session-grants/{sessionId}/release`，JSON 请求体为 `{}`。退出登录先关闭该身份的受管会话并限时等待释放，再调用 `POST /v1/logout`。释放失败时由租约到期回收名额。短暂网络错误可在有效期内重试，授权或资源策略到期未更新时受管会话结束。停用账号或删除设备会阻止后续授权和续租。

Avalonia 控制中心的账号功能集中在「设置 → 账号」：浏览器登录、退出登录、刷新账号设备，以及把本机登记到账号（登记本机、刷新设备证书、解除绑定）。账号设备直接出现在「设备」页，连接时按设备 ID 申请会话授权。账号 token 和最近连接密码通过平台密钥库加密保存（Android Keystore、Windows DPAPI、macOS Keychain）；设备登记凭据（`account.cert`、`account.id`、`account.refresh`）由主机状态目录持有，控制中心不保存第二份。「解除绑定」会先删除服务器上的设备记录，再清除主机证书；服务器不可达时不会只清本地。

### 预编译镜像

[relay-image 工作流](../.github/workflows/relay-image.yml)构建包含 Master 和 Forwarder 的 amd64、arm64 镜像。正式发布遵循[正式发布流程](RELEASE.md)，手动运行 `release.yml`，由它调用镜像工作流并创建版本标签；已有同名标签或 Release 会被拒绝。不要提前手动创建或推送版本标签。

| 触发 | 镜像标签 |
|---|---|
| 正式 `release.yml` 调用，版本 `1.2.3` | `1.2.3`、`1.2`、`1`、`latest`、`sha-<commit>` |
| 预发布版本调用 | 版本标签、`sha-<commit>`，不更新 `latest` 和主次版本浮动标签 |
| 推送到 `main` | `main`、`edge`、`sha-<commit>` |
| Pull request | 只构建并冒烟运行，不推送 |

服务器可用 `REMOTEFLASH_RELAY_IMAGE` 固定版本或摘要。发布用 Compose 与 Enterprise 模板拓扑相同，但默认项目名分别是 `remoteflash-release` 和 `remoteflash-enterprise`。从源码栈切换时必须用 `-p` 沿用原项目名，或显式映射原有数据库卷和签名卷；核对实际卷名、挂载和部署 ID 后再启动，避免创建空库或另一套占用相同端口的服务。不得删除原卷或重新生成现网密钥。

下面的密钥生成命令仅供全新部署。已有部署应复用原环境文件、密钥文件和数据库密码，并按[维护窗口步骤](#升级到动态资源策略)切换镜像。

```bash
umask 077
cp -n .env.enterprise.example "$HOME/.remoteflash-enterprise.env"
chmod 600 "$HOME/.remoteflash-enterprise.env"
# 编辑此文件：设置部署 ID、实际 IPv4、客户 API 的 HTTPS 地址，并生成两个密钥文件和一个数据库密码
printf '%s' "$(openssl rand -hex 32)" > forwarder_secret
printf '%s' "$(openssl rand -hex 32)" > admin_key
chmod 600 forwarder_secret admin_key
docker compose --env-file "$HOME/.remoteflash-enterprise.env" \
  -f docker-compose.release.yml up -d
```

首次发布后把 GHCR 包设为 public，或在服务器上执行 `docker login ghcr.io`。端口与控制台发布方式与 `docker-compose.enterprise.yml` 相同。跟踪 `latest` 也必须执行上述维护窗口与备份、证书刷新流程，不能直接在线 `pull/up` 滚动替换。以下示例假设原项目名为 `remoteflash-enterprise`，若原部署使用其他名称，所有命令均替换为该名称；`stop` 应使用旧部署的 Compose 文件，不能另起一套栈。

```bash
docker compose -p remoteflash-enterprise --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.enterprise.yml stop master forwarder1 forwarder2
# 此处备份数据库与签名卷，并完成主机状态目录备份；保留原有卷和密钥。
docker compose -p remoteflash-enterprise --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.release.yml pull
docker compose -p remoteflash-enterprise --env-file "$HOME/.remoteflash-enterprise.env" -f docker-compose.release.yml up -d
# 完成主机、控制端和已安装服务升级，刷新 v2 证书并验收后再恢复业务流量。
```

## 构建 Windows 端

准备 Visual Studio 2026 的 MSVC x64 C++ 工具链、CMake 3.24 或更新版本、Ninja、Git、已初始化的 vcpkg 和 .NET 11 SDK。不再需要 Qt/Flutter 工具链。从仓库根目录执行，将示例 vcpkg 路径换成实际路径。

.NET 11 SDK 只要 `dotnet` 在 PATH 上即可（scoop、官方安装程序和 CI 的 setup-dotnet 都满足）；不在 PATH 时设置 `DOTNET_ROOT`，CMake 才会回退到 `%USERPROFILE%\.dotnet`。不要固定 `MSBuildSDKsPath`：它会让 MSBuild 用一个 SDK 的 targets 加载另一个 SDK 的任务程序集（`MSB4062`），SDK 升级后同样失效，`build.ps1` 以及 master 的 publish 和测试都会主动忽略这个变量。

```powershell
$env:VCPKG_ROOT = 'C:\vcpkg'
cmake --preset win-release
cmake --build --preset win-release
ctest --preset win-release
```

CMake 会调用 `dotnet publish` 把 master 发布到 `bin/master`，与 Avalonia 客户端分开。只构建 forwarder 时可设置 `-DREMOTEFLASH_BUILD_MASTER=OFF`。

Avalonia 客户端单独构建：

```powershell
dotnet publish avalonia/src/RemoteFlash.Desktop/RemoteFlash.Desktop.csproj `
  -c Release -r win-x64 -o build/win-release/app
```

带 `-r` 时桌面客户端默认自包含发布，运行时使用 JIT。发布目录包含 .NET 运行时、托管程序集和原生依赖，不需要另外安装 .NET 运行时。Windows 原生组件仍需使用 MSVC 工具链构建。

原生 DLL、主机和 FFmpeg 依赖都声明为 publish 项，因此 `app` 目录本身就是完整的便携布局，可以发布到任意目录，不依赖 CMake 的 `bin`。`bin` 保留 CMake 的可执行文件、测试和 `master/`；`app` 只包含客户端运行所需的文件。

[构建预设](../CMakePresets.json)使用系统 vcpkg（`VCPKG_ROOT`），vcpkg 依赖见[清单](../vcpkg.json)。首次配置完成后可运行 [build.ps1](../build.ps1)（`powershell -ExecutionPolicy Bypass -File build.ps1`）构建、测试并把 Avalonia 桌面端发布到 `build/win-release/app`，日志写入 `build_log.txt`；它会先关闭占用构建输出的当前用户 `remoteflash*` 进程，这一步不需要提权。已安装的服务以 LocalSystem 运行，只能由管理员停止，脚本默认不去动它：服务二进制被锁时构建直接失败并提示先手动停服务，加 `-Elevate` 才会经 UAC 停止服务。没有 CMake 缓存时会自动配置；加 `-Configure` 可强制重新配置，加 `-Installer` 可继续生成安装包（需要先发布客户端），只改 C++ 时加 `-SkipAvalonia`，不想跑测试时加 `-SkipTests`。

安装包由 `tools/installer/build_installer.ps1` 装配和打包：脚本先检查发布目录中的客户端及原生依赖，把客户端、`remoteflash_service.exe` 和可选的 `vc_redist.x64.exe` 复制到干净 stage，再调用 Inno Setup 输出 `tools/installer/Output/remoteflash-<version>-setup.exe` 及同名 `.sha256`（内容为 `<sha256>  <文件名>`，无尾随换行）。可用 `-AppDir`、`-NativeBinDir`、`-StageDir` 指向临时目录做本地验证而不覆盖现有产物，`-Hash` 写入文件描述，`REMOTEFLASH_RELEASE_VERSION`（允许 `v` 前缀）覆盖版本号。核对时比较 `Get-FileHash <setup.exe> -Algorithm SHA256` 与 `.sha256` 内容，并检查文件名和安装程序版本信息。

从 `build/win-release/app/` 启动 `remoteflash.exe`。便携分发时保留整个目录，目标机器需安装 x64 Microsoft Visual C++ Redistributable。

## 构建 macOS 控制端（仅 Apple 芯片）

macOS 目前只作为控制端连接 Windows 主机，不能共享本机。本机开发安装 .NET 11 SDK、Xcode 命令行工具和 Homebrew 依赖：

```bash
brew install cmake ninja pkg-config libsodium libuv spdlog fmt ffmpeg catch2
cmake --preset mac-release
cmake --build --preset mac-release
ctest --preset mac-release --output-on-failure
dotnet publish avalonia/src/RemoteFlash.Desktop/RemoteFlash.Desktop.csproj \
  -c Release -r osx-arm64 -o build/mac-release/app
```

开发机直接使用 `build/mac-release/app/remoteflash`；这个 Homebrew 依赖布局只适合本机。CI 用 vcpkg 的 `arm64-osx` 静态 triplet 构建可分发依赖，并经 `tools/macos/build_app_bundle.py` 生成 `remoteflash.app` zip。当前包只做 ad-hoc 签名、未公证：首次打开需要在 Finder 中右键选择「打开」，或在「系统设置 → 隐私与安全性」中允许。

## 构建 Linux 端（X11）

需要 GCC 13 或 Clang 17 以上、CMake 3.24 以上、Ninja、pkg-config、vcpkg 和 .NET 11 SDK。FFmpeg 和 X11 用发行版的包，libsodium（需要 Xwing KEM，发行版的版本太旧）、libuv 和 spdlog 由 vcpkg 构建。以 Ubuntu 24.04 为例：

```bash
sudo apt-get install ninja-build pkg-config autoconf automake libtool autoconf-archive \
  libavcodec-dev libavutil-dev libswscale-dev libva-dev \
  libx11-dev libxext-dev libxtst-dev libxfixes-dev libxrandr-dev libxdamage-dev clang zlib1g-dev
export VCPKG_ROOT=$HOME/vcpkg
cmake --preset linux-release -DREMOTEFLASH_BUILD_MASTER=OFF
cmake --build --preset linux-release
ctest --preset linux-release
dotnet publish avalonia/src/RemoteFlash.Desktop/RemoteFlash.Desktop.csproj -c Release -r linux-x64 -o build/linux-release/app
```

`build/linux-release/app/remoteflash` 是控制中心，`remoteflash_host` 和 `libremoteflash_ffi.so` 在同一目录。主机采集 `$DISPLAY` 指向的 X 屏幕，状态和日志写 `$XDG_CONFIG_HOME/remoteflash`（默认 `~/.config/remoteflash`），收到的文件存到 xdg-user-dirs 配置的下载目录（默认 `~/Downloads`）下的 `remoteflash/`。控制中心把 `control.json` 里的凭据用 `~/.config/remoteflash/secret.key`（权限 0600）里的随机密钥做 AES-GCM 加密。

Linux 端的限制：

- 只支持 X11；Wayland 桌面上客户端经 XWayland 运行，主机无法采集 Wayland 会话。
- 没有服务模式：主机作为当前用户的进程运行，采集不到登录界面和锁屏。
- 远端光标由客户端直接画进视频帧，目前只区分箭头和文本光标两种形状。
- 同一个 X 显示上同时运行主机和控制端会造成输入回显（XTest 注入的事件没有来源标记），环回测试时把主机放到另一个显示上，例如 `Xvfb :1` 加 `DISPLAY=:1 remoteflash_host`。

## 共享和连接

Windows 主机默认使用 DXGI 捕获显示器。如果远端任务栏区域显示为黑条，可以在 PowerShell 中执行 `$env:REMOTEFLASH_CAPTURE = 'wgc'`，再从同一个终端启动便携控制中心并开启共享（先退出已运行的控制中心）。主机日志出现 `Windows Graphics Capture active` 表示已切换。WGC 启动失败时，日志会记录错误码并回退到 DXGI。服务启动的主机不会继承该终端的环境变量。

1. 在被控的 Windows 电脑启动 `remoteflash.exe`，进入「共享本机」点击「开始共享」，把这台电脑的 9 位设备 ID 和访问密码发给要连接的人；端口、显示器和密码在「设置 → 本机共享」里配置。帧率、码率和色彩模式不属于主机设置：控制端在会话页按自己的网络和设备选择，主机按显示刷新率和编码器能力给出上限。通过中继服务连接时，先在「设置 → 加入服务器」选择「中继服务」，再粘贴服务器连接串（`host:47811#访问密钥`），或手动填写中继地址；中继服务需要访问密钥。
2. 在控制中心「设备」页点「添加设备」保存设备 ID（跨网络）或局域网主机地址加端口，或点「快速连接」直接连一次（不保存到设备列表）。账号设备、已保存设备和最近连接合并在同一个列表里，按最近连接排序；点设备行或「详情」会在右侧展开详情栏，选择「远程连接」「观看模式」或「文件传输」后输入访问密码。详情栏会挤压设备列表而不是覆盖它，切换到别的设备时原地更新内容。
3. 连接成功后窗口切换到会话页；远程画面有焦点时所有可捕获的按键都发给主机（包括 Win、Alt+Tab 和其他软件的全局快捷键）。远端 `Ctrl+Alt+Del` 需要主机支持安全注意序列：Windows 服务主机在策略允许时会在「更多」菜单和 Android 快捷键面板提供发送入口，Linux/macOS 控制端按下本地 `Ctrl+Alt+Del` 也会转发；Windows 控制端无法截获本机的 `Ctrl+Alt+Del`，请用「更多」菜单发送。会话页工具栏提供画质、全屏、文件上传、关键帧和文本剪贴板按钮（剪贴板按钮只在 Android 显示，桌面自动同步），工具栏可以隐藏，全屏时自动隐藏，通过顶部手柄恢复；Android 另有软键盘/全键盘/快捷键面板和远端光标叠加。观看模式不发送鼠标、键盘和剪贴板，顶部显示「观看中」，点「接管控制」恢复操作；文件传输在连接成功后自动打开文件选择器。「断开」回到设备列表，共享主机继续运行。

临时密码默认在首次成功使用后轮换，也可设为每天轮换，或在「共享本机」页点「轮换密码」。永久密码可在「设置 → 本机共享」中配置，修改或清除前一直有效。两种密码都需要主机正在共享。临时密码轮换后，已接受该密码的会话会通过加密通道收到一个 10 分钟有效的重连凭据（`ReconnectCredential`，持久化在主机状态目录，活动会话每 5 分钟续期）；控制台会话切换或服务重启主机后，同一控制端会用该凭据自动重连，不再因为临时密码已轮换而卡在认证失败。凭据过期、控制中心重启或换成其他设备时仍需输入主机当前显示的临时密码；旧临时密码本身不会被重新接受。

控制端在会话页的「画质」里选择自己的媒体需求，主机在其硬件上限内执行：

| 档位 | 行为 |
|---|---|
| `省流` | 2 Mbps / 30 fps，4:2:0。 |
| `均衡` | 8 Mbps / 60 fps；编码器和色彩模式由主机按双方能力选择。 |
| `原画` | 不设码率和帧率上限，主机按显示刷新率与编码器能力输出。 |
| `精细` | 8 Mbps / 60 fps，4:4:4：保留彩色文字和 1 像素细线的完整色度；桌面 GPU 没有 4:4:4 硬件解码，客户端会回落到软件解码再上传纹理，高分辨率高帧率下 CPU 占用明显。 |
| `极速` | 灰度模式：主机去色后再编码，色度平面恒定，编码开销和码率更低，适合弱网或高帧率。 |

主机在握手收到客户端能力后才会采用客户端请求的 4:4:4，GPU 或编码器不支持时自动回退到 4:2:0 并写入日志。AV1/VP9 需要客户端在 `Hello` 的 `codecCaps` 中显式声明对应能力位（bit 5/6），旧客户端或未声明能力的客户端不会收到这两种码流；主机默认自动选择仍保持 HEVC/H.264，只有会话画质显式选择（或主机 `--codec av1|vp9`）且主机编码器、策略和客户端都允许时才会启用。AV1/VP9 首版不声明 4:4:4，只提供 4:2:0（含灰度）；多客户端共享管线时取显式能力交集，编码器运行时打开失败会自动回退并记录日志。企业策略新增 `av1`/`vp9` 权限位（旧签名策略默认拒绝），并继续受 `chroma420`/`customQuality` 等已有策略约束。主机连接后通过 `MediaInfo` 公布自己的编码器、色彩和刷新率上限，客户端再用 `SessionConfig` 提交码率、帧率、编解码器和色彩需求；主机始终只收紧、不放大这些需求。

也可在 `build/win-release/bin/` 中直接启动主机，用于脚本或调试；`--fps`、`--bitrate`、`--codec`、`--chroma` 仍可作为调试/策略覆盖，默认 `auto` / `0` 表示按显示和编码器能力。控制中心会按「设置」页的端口、显示器和其他共享选项启动同一个主机进程。

加入企业服务并登记本机后，控制中心会写入 `account.cert`、`account.id` 和 `account.refresh`，主机启动时自动加载。服务模式由 `remoteflash_service.exe` 以 SYSTEM 权限写入服务状态目录，便携模式写用户目录。「设置 → 账号」里可以登记本机、刷新设备证书、解除绑定；账号设备在「设备」页连接，连接时自动申请会话授权，Android 端同样可用。

### 控制端

Avalonia 控制端（`avalonia/`）是唯一的 Windows/macOS/Linux/Android 控制端实现，桌面和 Android 共用一套 C# UI，通过 `rf_*` C ABI 复用同一个会话层。macOS 目前是控制端：可以连接 Windows 主机，但不提供共享本机；系统快捷键捕获仍受平台限制。构建、功能状态和限制见 [avalonia/README.md](../avalonia/README.md)。

Android 端提供同样的设备、共享本机、设置三页，以及 Keystore 密码缓存、软键盘/全键盘/快捷键面板、远端光标、按视频宽高比约束的画面、沉浸式全屏、画质预设和文件上传；主机到控制端的下载/续传仍未实现。共享链接/二维码已在「共享本机」页生成并可复制，Windows/Linux/macOS/Android 的 URI 协议唤起与首页链接浮层的扫码入口已接入：链接只预填并等待显式确认，Android 通过系统文档选择器选择二维码图片，当前不含系统相机直接拍照入口。

控制端外观在「设置 → 外观与显示」里切换：跟随系统、浅色或深色，立即生效并保存；会话页始终是深色。窗口标题栏、边框和缩放保持各系统原生，不自绘。自动化截图时可用环境变量 `REMOTEFLASH_APPEARANCE=light|dark|system` 只覆盖运行时外观，不写设置。

### 连接路径与隐私

快速连接中的「局域网连接」不依赖服务器设置。若要跨网络连接，可在「设置 → 加入服务器」启用服务器，再选择「中继服务」（独立 Forwarder）或「企业服务」。企业受管主机仍要求企业会话授权。

| 模式 | 行为 |
|---|---|
| 局域网连接 | 直接向主机建立 UDP 会话，无需中继。首次连接显示主机指纹，需与主机控制中心「共享本机 → 主机指纹」核对确认；确认前不建立会话，确认后写入 `known_hosts`，后续连接强制验签，指纹变化时拒绝连接。 |
| 通过中继服务或企业服务连接 | 通过中继发现和配对。UDP 中继、UDP 打洞直连和 TCP 中继同时作为候选建立并持续测量 RTT、抖动和丢包；客户端自动选用评分最好的路径，接口或网络质量变化后在 2–3 秒内切换到存活备用路径。UDP 完全不可用时直接用 TCP 中继建立会话。 |
| 强制中继 | 通过服务器连接且双方均开启时，跳过 UDP 直连尝试。可在设置中开启，Windows 命令行也可使用 `--force-relay`。在 UDP 发现流程中，发现服务仍会向双方发送对端的公网 IP 和端口。 |

连接过程中状态栏会显示当前阶段（解析地址、查询中继、连接主机、握手认证、激活会话）和已经过的时间。超时提示按阶段区分，中继无响应不会被误报成主机离线。丢失路径后，客户端优先尝试存活的备用路径。普通会话在原生恢复窗口结束后可按 1/2/4/8 秒间隔重建。受管会话只能在有效授权内恢复，恢复失败后结束会话，再次连接须重新申请授权。密码错误、主机指纹变化和协议版本不匹配不会自动重试。手动「断开」会停止重连。

访问密码只在端点本地用于派生密钥。会话载荷端到端加密。通过服务器连接时，控制端使用服务端提供的主机身份或已固定的指纹校验主机；局域网连接在首次确认后按指纹固定主机身份。中继服务可见发现与配对信息、连接地址、初始握手和明文包头。

### Windows 服务模式

管理员安装时可选装 Windows 服务。服务在活动控制台会话中以 LocalSystem 运行共享主机，启动主机需要管理员授权。控制中心的「开始共享」优先连接已安装的服务（`\\.\pipe\remoteflash-service`）；服务正在运行但当前进程未提权时，服务返回 `elevation-required`，控制中心用一次性 UAC 助手重发同一条 `start` 命令。服务未运行或未安装时回退到便携主机（可启动时会先尝试启动服务）。最后一个控制中心断开后，共享主机停止。当前服务模式覆盖已登录用户发起的共享，锁屏、UAC 和快速用户切换仍需真机验收。

服务模式支持发送远端 `Ctrl+Alt+Del`（安全注意序列）：主机检测到 `sas.dll` 存在且机器策略允许服务模拟 SAS 时公布 `kCapSecureAttention`，客户端的请求走有序 `InputOpKind::SecureAttention`（还需要物理键盘权限且非观看模式）。主机通过 stdout 的内部行 `@service sas` 交给服务进程，服务在控制台会话令牌的模拟下调用 `SendSAS(FALSE)`。Windows 默认策略只允许辅助功能应用模拟 SAS，因此需要在组策略「计算机配置 → 管理模板 → Windows 组件 → Windows 登录选项 → 禁用或启用软件安全注意序列」中启用「服务」或「服务和辅助功能应用程序」，或设置注册表 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\SoftwareSASGeneration` 为 `1` 或 `3`；程序只读取该策略，不会修改。便携主机不公布该能力。

## 版本与发布

正式发版步骤、产物和客户端更新方式见[发布指南](RELEASE.md)。

## 文档

[开发指南](../AGENTS.md) · [身份与连接](identity-and-reachability.md) · [待办](../TODO.md)

## 许可证

本项目采用 [GNU Affero General Public License v3.0](../LICENSE)（AGPL-3.0-only）发布。
