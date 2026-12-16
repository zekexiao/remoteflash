# 身份、登记与连接路径

本文定义 remoteflash 里几件容易被混为一谈的事：中继部署配置、企业账号、设备登记、设备 ID 绑定、局域网连接。它给出职责边界和不变量，当前实现状态见第 6 节。

## 1. 一句话模型

不要问「现在是什么模式」。把问题拆成三个正交维度，任何字段、入口、UI 只回答其中一个：

| 维度 | 取值 | 回答的问题 |
|---|---|---|
| 到达方式 | `Direct` / `Relay` | 数据包怎么到对端 |
| 服务器角色 | `Forward`（独立转发服务）/ `Enterprise`（企业 master） | 谁负责发现、签发和授权 |
| 设备归属 | 本机保存 / 组织所有 | 这台设备归谁管、能不能被别的账号连 |

现在的混乱来自用一个「服务器地址」同时推导到达、授权和归属，再用「注册」一个词覆盖多种生命周期。

## 2. 术语

| 术语 | 定义 | 权威存储 | 代码锚点 |
|---|---|---|---|
| **中继连接串** | 一条可粘贴的 `host:port#key` 或 `remoteflash://forward?...`，只承载转发服务的地址和访问密钥 | 不存储，解析后写入中继配置 | `RelayLinkFormat` |
| **中继配置** `ServerProfile` | `{ Mode, Address, AccountOrigin? }`，是服务器部署参数，不是用户或设备身份；访问密钥另存为按服务器作用域加密的 `ServerKeyBlobs` | 控制端 `control.json` 的 `ServerProfile` / `RelayAddress` / `ServerKeyBlobs` | `ControlSettings`、`ServerProfile` |
| **账号** Account | 邮箱 + 密码的用户身份，属于一个组织 | master 的 PostgreSQL 账号库 | `AccountService` |
| **账号会话** AccountSession | 浏览器登录后拿到的 bearer token | 平台密钥库（`AccountTokenBlob`） | `AccountApi.LoginBrowserAsync` |
| **主机身份** HostIdentity | 主机的长期 ed25519 密钥，所有模式都靠它做握手认证 | 主机状态目录 `identity.key` | `host/main.cpp`、`loadOrCreateIdentityKey` |
| **设备登记** HostEnrollment | 把一个主机身份绑定到组织账号，得到 9 位设备 ID、设备证书和刷新凭据 | master 账号库 + 主机 `account.cert` / `account.id` / `account.refresh` | `EnterpriseDirectory.ClaimJoinLink`、`HostManager` |
| **设备证书** DeviceCert | 账号私钥签名的 `{deviceId, hostKey, tenant, 有效期}`，默认 90 天。v2 证书仅用于证明身份 | 主机 `account.cert` | `AccountService.MakeDeviceCert`、`relay_protocol.h` |
| **资源策略** ResourcePolicy | Master 根据设备归属计算权益并签名，主机在注册时接收，套餐变更后单独更新 | 受管主机 | `ResourcePolicy.cs`、`resource_policy.h` |
| **会话授权** SessionGrant | 控制端为某次连接申请的 v6 授权（RFSG，271 字节），签名可离线验证，最长租约 30 秒 | 只在控制端内存里，不落文件 | `SessionGrant`、`AccountApi.SessionGrantAsync` |
| **设备 ID** DeviceId | master 分配的 9 位数字，中继模式的会合句柄 | 账号库（登记时）或本机生成（非企业模式） | `NewDeviceIdLocked`、`loadOrCreateDeviceId` |
| **中继绑定** RelayBinding | `deviceId -> hostKey`，运行时 `Register` 维护，供 `LookupId` 发现 | master 的绑定表 | `UpdateBinding`、`ForgetId` |
| **注册链接** JoinLink | 企业部署里组织管理员签发的 `https://<origin>/join#<token>`。它只承载一次性 token；中继端点、账号 origin、部署 ID 和 issuer key 都由服务器下发 | master `enterprise_join_links`（只存 token 的 SHA-256） | `EnterpriseDirectory.CreateJoinLink`、控制端 `JoinLink` |
| **分享链接** ShareLink | `remoteflash://connect?mode=...&port=...` 只描述目标地址、设备 ID 和可选中继端点；**绝不含访问密码**，解析器还会拒绝 `password`/`key`/`access_key` 等参数 | 不存储，复制或二维码一次性展示 | `ShareLink`、`IncomingLink`、`SharingViewModel.BuildShareLink` |
| **设备控制策略** DevicePolicy | 服务器按设备决定这台电脑能不能远程别的电脑；登录是必要条件但不是充分条件 | master `enterprise_device_control` | `EnterpriseDirectory.PolicyFor`、`SettingsViewModel.RefreshDevicePolicyAsync` |
| **直连** Direct | 控制端直接向 `host:port` 建 UDP，不需要任何服务器 | `known_hosts` 指纹 pin | `stream_client.cpp`、`net_session.cpp` |

**不要再这样叫：**

- 「注册串」→ **中继连接串**。它是部署配置，不注册任何东西。
- 「注册本机」→ **登记到组织**。它做的是 enrollment + claim。
- 「离线模式」→ **局域网连接**。它与是否加入服务器无关。
- 「服务器注册」→ 说清楚是 **中继部署**、**中继绑定** 还是 **企业账号**。
- 「注册链接」登记的是一台电脑（enrollment + claim），不创建用户，也不等于「注册账号」。

## 3. 三个维度

### 3.1 到达方式：Direct 与 Relay 互斥，但 Direct 永远可用

- `Direct`：需要 `Host + Port`，不需要服务器。首次连接显示主机指纹，用户确认后写入 `known_hosts`，之后强制验签。pin key 是 `ip:host:port`。
- `Relay`：需要 `DeviceId` 和中继地址。服务器负责 `LookupId` 发现、UDP 打洞和 TCP 转发。pin key 是 `DeviceId`。
- 判定依据是「有没有 DeviceId」，不是「有没有填服务器地址」。
- **不变量**
  - 一次连接只能有一个到达方式：`DeviceId` 与 `HostPort` 二选一，不再靠「是不是 9 位数字」猜。
  - 配置了服务器也可以直连；没有服务器就不能用设备 ID。
  - `ForceRelay` 只在 Relay 下有意义；Direct 下忽略而不是报错。
- 列表、最近连接、密码缓存都以「到达目标」为 key：设备 ID 或 `host:port`，两者不互相冒充。

### 3.2 服务器角色：独立 Forward 与企业 master

服务器只有两种形态，职责不重叠：

1. **独立 Forward**（`remoteflash_forwarder --standalone`）：只做发现和转发，访问密钥是它的准入条件，没有账号、没有 HTTP 接口、没有组织。控制端在「设置 → 加入服务器 → 中继服务」里填它的地址和访问密钥，连接串形如 `host:47811#访问密钥`。
2. **企业 master**（`remoteflash_master`）：只做企业部署。启动必须给出 `--deployment-id`、`--public-addr`、`--admin-addr`（端口须与 `--public-addr` 不同）、`--account-dir`、转发密钥、管理密钥和 `REMOTEFLASH_POSTGRES`；没有 `--mode` 开关，没有 SQLite 状态文件，也不开放中继或接受访问密钥。

- 客户端凭据的选择应与服务端角色一致：Forward 用访问密钥，企业 master 用账号会话授权。
- **不变量**
  - 一个部署只有一种服务器角色；客户端不能把企业 master 当转发服务用，反之亦然。
  - 企业 master 永远要求账号；访问密钥不再是 master 的准入方式。
  - 角色由用户在「设置 → 加入服务器」里显式选择，不靠连接失败后猜测；企业 master 另外用 `/v1/meta` 下发部署身份，控制端据此校验自己连的是不是同一个部署。

### 3.3 设备归属：本机保存与组织所有是两回事

| 归属 | 产生方式 | 服务器是否有记录 | 可分享 | 删除语义 |
|---|---|---|---|---|
| 本机保存 | 手动添加 / 最近连接 | 否 | 否 | 只删本地 |
| 组织设备 | 主机用注册链接登记后归组织所有 | 是（账号库） | 否（没有设备共享） | 删除服务器设备并撤销 |

- **唯一真相源**：设备是否已登记，以服务器账号库 + 主机状态目录的 `account.cert` / `account.id` 为准。控制端的 `AccountDeviceId` / 刷新凭据只能是缓存镜像，不能单独宣布「已登记」。
- 主机侧的 `account.id` 必须与证书里的 `deviceId`、本机 `identity.key` 的 `hostKey` 一致；任一不符，主机应拒绝启动中继注册。
- 账号设备、本机保存、最近连接可以出现在同一个列表，但每行必须能看出「到达方式」和「归属」，不能用同一套样式掩盖来源。

## 4. 生命周期与责任

### 4.1 部署

1. 管理员选定服务器角色：独立 Forward 或企业 master。
2. 管理员发布连接入口：转发服务发布中继连接串（地址 + 访问密钥），企业 master 发布注册链接。
3. 客户端解析输入，只更新服务器配置，不触发登录、不登记设备。
4. 企业 master 的客户端用 `/v1/meta` 核对部署身份与保存的部署 ID 是否一致，不一致就要求重新加入该服务器。

### 4.2 账号

- 浏览器登录（`/v1/signin/start` → `/v1/signin/poll`）→ bearer token；`/v1/logout` 清 token。
- 登录后，控制端携带账号 token 调用 `GET /v1/account/entitlements`。「我的套餐」显示生效权益、限制来源和用量。设备可见性、组织授权、账号权益和目标主机策略共同约束连接。客户端在允许的路径中择优。
- 登录失效时清除 token 并结束依赖该身份的会话。暂时的网络错误允许在授权有效期内重试。RFSG 租约最长 30 秒，主机资源策略最长 45 秒，任一到期未更新都会结束受管会话。
- 正常断开、取消或取得授权后启动失败时，控制端以签发时的账号向原 Master 发送 `POST /v2/session-grants/{sessionId}/release`，请求体为 `{}`。退出登录先关闭对应受管会话并限时等待释放，再撤销 token。网络失败时由租约到期回收并发名额。续租和路径切换沿用同一名额。

#### 受管会话的状态确认与定向撤销

1. 主机在激活时和活跃期间约每 5 秒用设备私钥签发 `GrantStatus`（61），报告设备 ID、授权 JTI、活动状态和时间。Master 检查注册通道、设备公钥、签名和时间，再更新对应租约。活动报告不代替控制端续租。
2. 正常结束时，主机先持久化已结束的 JTI，再发送签名结束报告。Master 确认后拒绝该 JTI 的发现和续租，迟到的活动报告不能恢复已结束的会话。主机也会拒绝在新握手上重用该 JTI。已认证的路径切换保留原会话，不触发此结束流程。
3. 管理员撤销授权或控制端主动释放时，Master 停止允许该 JTI 发现和续租，并向主机发送由签发方签名的 `RevokeGrant`（62）。主机核验设备和签名后仅断开匹配的会话，并以结束报告确认。撤销先于首次连接到达时，主机也会记录该 JTI。重复通知可补发确认，不影响其他会话。

**回收边界：**从未报告激活的授权撤销后即可归还名额。对已报告激活的授权，释放接口成功只表示 Master 已接受撤销；在收到主机结束确认前，仍按已签发租约的有效窗口占用并发名额。主机异常退出或网络中断导致确认丢失时，Master 在窗口内重发定向撤销，到期后回收名额。控制端断线、本地关闭标签或撤销请求成功都不能单独证明主机已结束会话。

### 4.3 主机登记（enrollment + claim）

登记只有一条路径：组织管理员签发的注册链接，流程见 4.6。控制端读取主机身份公钥（通过服务管道或便携状态目录），向服务器换到设备 ID、设备证书和刷新凭据；证书与 `account.id` 写入主机状态目录，服务模式由服务进程写，便携模式写用户目录。证书到期前用 `refreshToken + hostKey` 刷新（`POST /v1/devices/refresh`）；主机身份变化必须重新登记，不能续期。

**解除绑定必须是三处一起：**

1. 服务器删除设备并写撤销时间点；
2. 主机删除 `account.cert` / `account.id`；
3. 控制端清掉缓存的 deviceId、刷新凭据和证书到期时间。

只清本地会让服务器仍然认为设备存在。

### 4.4 运行时注册与发现

- 主机每 10 秒向服务器 `Register(deviceId, hostKey, credential)`。
- 控制端每次连接向服务器 `LookupId(deviceId, credential)`。
- 独立 Forward：两者都带 HMAC 访问密钥；`Register` 首次绑定 `deviceId -> hostKey`，之后身份变化返回 `IdMismatch`。
- 企业 master：`Register` 带设备证书并由主机私钥签名；`LookupId` 走企业会话授权（v6 RFSG），master 离线验签，并查询撤销时间点。
- v2 设备证书共 138 字节，前 74 字节为签名区，后 64 字节为签名。证书中已移除码率字段。升级时用原设备身份和刷新凭据重新签发，不能裁剪旧证书。
- Master 在注册和权益变化时向主机下发绑定设备 ID 与主机公钥的签名策略 `RFP1`。有效期最长 45 秒，遇到更早的策略变更时间会缩短。主机验签并检查序号和有效期，按当前路径实施限制并回执。活跃会话通过 `AllowUpdate` 和 `MediaInfo` 同步权限及媒体上限。控制端的 `POST /v1/device/policy` 用设备凭据读取本机策略，与主机接收签名策略分别进行。
- 撤销：删除设备或停用账号写入撤销时间点，master 拒绝更早签发的证书和授权。

### 4.5 局域网连接

- 不 `Register`、不 `LookupId`、不需要账号。
- 首次连接等待用户确认指纹；确认前不派生会话密钥、不发送加密流量。
- 确认后写入 `known_hosts`，之后未签名或指纹变化的 `KeyReply` 一律拒绝。
- 未受管主机支持按 IP 和端口直连，首次连接须确认指纹。受管主机即使处于同一局域网，也拒绝普通密码直连。企业设备 ID 会话可以使用获准的 LAN 或 P2P 数据路径，仍须持有有效的企业授权和资源策略。
- 切换受管路径时，控制端在新握手上重新签署 `ManagedOpen` 证明。主机验证新握手记录、原会话 nonce、JTI、发起人、控制端公钥和权限，要求原租约有效且新授权到期时间不早于原授权，并检查目标路径策略。通过后才替换旧路径，保留原会话的时长、活动时间和已计费字节。单独发送 `SwitchPath` 或重放旧证明不能接管会话。

### 4.6 企业接入（注册链接）

1. 组织管理员在企业控制台签发注册链接，可限制使用次数和有效期。**链接不携带控制策略**。
2. 用户在控制端「设置 → 加入服务器 → 企业服务」粘贴整条链接。控制端先 `POST /v1/join` 读链接授权的内容（不消耗次数），再 `POST /v1/join/claim` 提交 token、主机公钥和本机的 `allow_control`。
3. 服务器返回设备 ID、设备证书、刷新凭据和控制策略。控制端把证书写入主机状态目录，应用服务器下发的中继端点与账号 origin，然后重启共享。
4. **能不能远程别的电脑以本机设置为准**：登记时主机报什么，服务器就存什么；组织管理员之后可以用控制台或私网 API 改写。控制端随后用设备自身凭据调 `POST /v1/device/policy` 重读策略：启动时一次，会话期间每分钟一次；策略撤销时结束正在进行的出站会话。

不能共享本机的客户端（macOS、Android）没有主机身份可登记，同一条链接只用来配置服务器，不消耗链接次数。这类客户端登录后同样受账号套餐、组织权限和目标设备策略约束。

**不变量**

- 企业模式的服务器配置只能来自注册链接或已保存的设置：不接受 `remoteflash://enterprise?` 连接串，也不允许把非企业档案切换成企业。
- 「能不能远程别的电脑」以服务器策略为准；登录是必要条件，但不是充分条件。
- 链接 token 不进日志：它放在 URL fragment，客户端用 POST body 提交，数据库只存哈希。

### 4.7 URI 协议、扫码与显式确认

- 注册自定义协议 `remoteflash://`：Windows 在 HKCU 写入 `Software\Classes\remoteflash`；Linux 写入 `~/.local/share/applications/remoteflash.desktop` 和 `mimeapps.list`；macOS 由应用包 `Info.plist` 的 `CFBundleURLTypes` 声明，并在原生库安装 `kAEGetURL` 处理；Android 在 `MainActivity` 上声明 `VIEW`/`DEFAULT`/`BROWSABLE` 的 `remoteflash` intent-filter，`OnCreate` 和 `OnNewIntent` 读取链接。
- 入口统一经 `IncomingLink.Classify` 区分：`https://.../join#<token>` 是企业注册链接，只填入「设置 → 网络」的注册链接输入框，用户仍需点击「加入服务器」；`remoteflash://connect?...` 是普通分享链接，只填入连接浮层并提示补充访问密码；`remoteflash://forward?...` 只填入中继连接串。任何入口都不自动连接或登记。
- 分享二维码和注册链接二维码可在首页连接浮层或设置的扫码入口选择图片解码（`QrCodeScanner` 使用 SkiaSharp + ZXing.Net，支持 PNG/JPEG 等二维码截图或照片）。Android 通过系统文档选择器选择二维码图片；当前不包含实时相机预览或系统相机直接拍照入口，需要真机核对系统选择器与图片来源。桌面端复用 Avalonia 存储选择器；Windows 桌面已验证注册表协议注册、Shell 唤起和单实例转发，macOS 非打包运行的裸可执行文件不会获得 LaunchServices 协议注册，需要构建 app bundle，Android 构建/安装需 Android workload 与签名配置。二维码解码、链接解析和拒绝密码字段有单元测试，真机扫码仍见 TODO。

## 5. 目标契约

### 5.1 不变量

1. 一次连接只有一个到达方式（`DeviceId` XOR `HostPort`）。
2. 一个部署只有一种服务器角色；客户端按用户在设置里选定的角色连接，不靠试错。
3. 设备是否已登记，以服务器账号库 + 主机 `account.cert` / `account.id` 为准。
4. 「解除绑定」同时处理服务器设备、撤销时间点、主机证书、控制端缓存。
5. 按 IP 和端口连接未受管主机无需服务器。通过企业设备 ID 建立的会话即使数据直达主机，也依赖 Master 续租和策略更新。
6. 敏感凭据（账号 token、会话授权、刷新凭据、访问密钥）只进平台密钥库或内存，不进命令行、不进明文日志、不落文件。
7. 协议变更同时覆盖 Windows 主机、共享会话层、Android FFI、master 和 forwarder，并以固定字节测试为准。
8. 企业模式的服务器配置只能来自注册链接；「能否远程他人」以服务器下发的设备控制策略为准。

### 5.2 能力发现

企业 master 在**客户 API 监听器**（`--public-addr`）上提供无鉴权的 `GET /v1/meta`，返回部署身份、issuer key、中继端点和账号 origin：

```json
{
  "mode": "enterprise",
  "deployment_id": "enterprise-example",
  "account_required": true,
  "issuer_key": "<hex>",
  "relay": "relay.example.com:47810",
  "account_origin": "https://relay.example.com"
}
```

规则：

- `mode: "enterprise"` 表示这是一个企业部署：控制端按企业流程显示登录与主机登记入口。
- `deployment_id` 必须与已保存的部署 ID 一致，否则控制端要求重新加入这个服务器。
- 转发服务没有能力接口：它是独立进程，客户端只按用户填写的地址和访问密钥连接。
- 能力查询失败时按「部署身份未知」处理，保留局域网连接，不阻塞其它操作。

注意：`/v1/meta` 只暴露部署能力，不暴露任何用户或设备数据。

### 5.3 连接目标显式化

控制端的连接请求显式带 `target kind`：

- `DeviceId("123456789")` → Relay；
- `HostPort("192.168.1.20", 47800)` → Direct。

保存的设备、最近连接、密码缓存和主机指纹沿用同一套 key 规则（设备 ID 或 `host:port`），并由 `ConnectionTarget` 统一决定到达方式，避免「9 位数字」这种隐式规则散落在 `AddDevice`、`ConnectAsync`、`RefreshDeviceEntries` 里。

## 6. 实现状态

| 项 | 状态 | 落点 |
|---|---|---|
| 术语统一 | 已实现 | 用户可见处只剩「登记本机」「注册链接」；「注册串」→ 中继连接串，「注册本机」→ 登记本机，「离线模式」→ 局域网连接 |
| 能力发现 | 已实现 | master `GET /v1/meta`（客户 API 监听器）；控制端 `AccountApi.MetaAsync` + `ShowAccountSection` / `ShowRelayKey` |
| 解除绑定闭环 | 已实现 | `DELETE /v1/devices/{id}`；同时删除账号设备、写撤销时间点、清除中继绑定 |
| 单一真相源 | 已实现 | 主机 `account.cert` / `account.id` / `account.refresh`；控制端启动时读取，不再写 `control.json` |
| 显式连接目标 | 已实现 | `ConnectionTarget`；添加设备和快速连接都先选「局域网连接」或通过已加入的服务连接 |
| 统一注册表 | 已实现 | 账号设备删除、管理台删除和 `--forget-id` 都会同步中继绑定 |
| 注册链接接入 | 已实现 | master `POST /v1/join`、`/v1/join/claim`、`/v1/device/policy` 与控制台签发；控制端 `SettingsViewModel.JoinServerAsync`、`RefreshDevicePolicyAsync` |
| 会话授权 | 已实现 | master `POST /v2/devices/{deviceId}/session-grants` 签发 271 字节 RFSG；控制端 `rf_start_v2` 以内存缓冲传入，租约最长 30 秒 |

仍保留的边界：

1. `/v1/meta` 在客户 API 监听器上，反向代理必须放行；取不到能力时控制端拿不到部署身份，无法确认这台电脑是否已登记到当前部署。
2. 账号 token 与签发它的 master 绑定：切换服务器地址会清空本地登录，必须重新登录。
3. 控制中心在部署匹配且刷新凭据可用时自动续签即将到期的设备证书。仍不支持多 master 路由或跨 master 迁移设备。

## 7. UI 呈现规则

- **设置页**拆成两张卡，不混在一起：
  - 「服务器」：中继服务（地址、访问密钥、连接串粘贴/复制）或企业服务（注册链接）。
  - 「账号」：浏览器登录；登录后显示「登记本机 / 刷新证书 / 解除绑定」，并明确设备证书归属。
- **设备页**每行显示两个标签：到达方式（直连 / 设备 ID）和归属（本机 / 组织）。
- **连接入口**让用户显式选择「局域网连接」或通过已加入的服务连接，不再根据输入自动猜。
- **无服务器**时提示可以使用局域网连接；即使配置了服务器，局域网连接也仍然可用。
- **账号不可用**时在账号卡里说明原因（服务器未加入 / 网络不可达 / 登录失效），不禁用直连。

## 8. 非目标

- 不引入多 master 路由或多租户自动发现。
- 不改变端到端加密、9 位设备 ID 格式或单包 1200 字节上限。
- 不把账号登录作为使用转发服务的前置条件：独立 Forward 继续可用。
- 不改变「直连首次指纹确认」的安全模型。
