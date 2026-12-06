# 代理：把 CodeBuddy IDE 装成 Octopus 的 host

目标：CodeBuddy IDE 的对话、工具调用、审批 → Octopus 客户端（桌面/手机）；Octopus 下发的提示、审批 → IDE。
本目录是它的实现，`Octopus.CodeBuddyProxy` 就是那个代理。

## 一、它到底怎么把信息发到 Octopus 的服务器

先用一句话说清：**host 发给服务器的只有「注册」和「我要接哪条隧道」这两种控制消息，聊天内容不经过服务器解析**——内容走 device ↔ host 之间端到端加密的 SecureChannel，中继只做字节搬运。

### 1. 设备身份（`Security/DeviceIdentity.cs`）

- P-256 密钥对，私钥只在 keystore/文件里；公钥是 65 字节非压缩点 `0x04‖X‖Y`。
- 设备 id = `base32(SHA-256(pubkey)[0..16])`，26 个小写字符，即 `DevicePublicKey.DeviceId`。
- 所有签名都是 ECDSA-P256/SHA-256，格式 `r‖s`（`IeeeP1363FixedFieldConcatenation`），64 字节。

### 2. 登录拿访问令牌（`Relay/RelaySession.cs` + `RelayAccount.cs`）

服务地址默认 `https://octoterm.si`（`Directory.Build.props` 的 `OctopusServiceUrl`）。流程：

1. `POST /v1/auth/device`（设备码登录开始）→ 返回 `deviceCode / userCode / verificationUri`；
   人在这两个 URI 里确认（`RelayDeviceLogin.VerificationUriComplete`）。
2. `POST /v1/auth/token` 轮询，带 `deviceCode + signature` → 得到 `refreshToken`。
3. 之后每次连接前用 `refreshToken` 换 **access token**（`RelaySession.GetAsync`），
   访问令牌只有几分钟，`Margin = 60s` 提前换新；旧刷新令牌再用一次会被判为「被盗」。

`IRelaySessionStore` 只有一个 `LoadAsync/SaveAsync`，桌面版放钥匙串；本代理放在
`%LOCALAPPDATA%\OctopusCodeBuddyProxy\relay-session.json`（`FileRelaySessionStore`）。

### 3. host 上线：注册 + 等隧道（`Relay/RelayClient.cs` 的 `RelayHostLink.RegisterAsync`）

```
wss://<relay>/v1/host
Authorization: Bearer <access token>

← {"type":"challenge","nonce":"<base64 32 字节>"}
→ {"type":"register",
   "publicKey":"<base64 65 字节>",
   "name":"<设备名>",
   "signature":"<base64 ECDSA(SHA-256("octopus-relay/1 host\n" + nonce))>",
   "features":["password-access","protocol-v2","quic","p2p"] }
← {"type":"registered","deviceId":"<设备 id>"}
```

之后这条长连接只收控制消息（`RelayClient.cs:948`）：

- `{"type":"connect","tunnel":"<16..64 位字母数字>"}` → 有设备要进来，host 去接。
- `device-removed` / `idle-warning` / `host-update` / `features` / `activity` 等。

### 4. 接一条隧道 = 一次完整握手（`MeetAsync` → `ServeAsync`）

```
wss://<relay>/v1/tunnel/<tunnel>?role=host      （device 侧是 role=device）
```

连上后不是直接收发 JSON，而是先跑 **SecureChannel 握手**（`Security/SecureChannel.cs`）：

| 消息 | 方向 | 内容 | 长度 |
| --- | --- | --- | --- |
| M1 `Hello` | device→host | `0x01, version=1, flags, SHA256("octopus-remote/1 commit"‖ephemeral‖nonce‖identity)` | 3+32 |
| M2 `Reply` | host→device | `0x02, ver, hostEphemeral(65), hostNonce(32), hostIdentity(65), sig(64)` | 2+65+32+65+64 |
| M3 `Reveal` | device→host | `0x03, peerEphemeral(65), peerNonce(32), AES-GCM(identity‖sig‖kind‖name‖token)` | 1+65+32+… |
| M4 `Result` | host→device | `0x04, status, description, [passwordProof]` | — |

- 签名覆盖 `"octopus-remote/1 auth responder"` / `"auth initiator"` 与 transcript，防中间人。
- 双方 ECDH → HKDF-SHA256（`key i2r` / `key r2i`）→ 两条 AES-256-GCM 记录流；
  nonce = 4 字节 0 + 8 字节大端计数器，计数器就是记录在网线上的位置。
- 「配对」= M4 里 `status=Pending` + 六位 SAS 供人比对，或访问密码（PBKDF2 60 万轮，盐含 host 公钥）。

握手后的每条消息是一个 6 字节头 + 载荷（`Protocol/Frames.cs`）：

```
type(1) flags(1) channel(u32 LE)
 0x01 Request  0x02 Response  0x03 Notification  0x04/05 Ping/Pong
 0x10..0x17 终端输出/输入/快照/二进制流
flags 0x01 Droppable / 0x02 Compressed / 0x04 HighPriority
```

`Request/Response/Notification` 的载荷就是 JSON-RPC 风格（`RemoteConnection.cs:143`）：

```json
{"id":1,"method":"acp/attach","params":{"itemId":"…"}}
{"id":1,"result":{…}}  /  {"id":1,"error":{"code":-32602,"message":"…"}}
{"method":"acp/update","params":{…}}          // 无 id = 事件
```

### 5. 这一层用到的消息（就是「同步」与「下发命令」的载体）

| method | 方向 | 作用 |
| --- | --- | --- |
| `host/info` | device→host | 主机名、系统、版本 |
| `project/list` / `project/create` | device→host | 项目（= 本机文件夹） |
| `item/list` | device→host | 项目下的会话/终端 |
| `agent/catalog` | device→host | 可用智能体 |
| **`acp/attach`** | device→host | 订阅一个 GUI 对话，返回 `{state, entries[]}` |
| **`acp/update`** | host→device | 增量推送：`upserts / removed / state` |
| **`acp/prompt`** | device→host | 发提示词（等同于在本机输入） |
| **`acp/respond`** | device→host | `{itemId, entryId, optionId}` ← **远程点通过/拒绝** |
| `acp/cancel` | device→host | 停止当前回合 |
| `acp/history` | device→host | 往前翻历史 |
| `fs/*`、`git/call`、`session/*`、`bot/*`、`ssh/*` | — | 文件、Git、终端、机器人、隧道 |

审批的形状（`AcpMessages.cs`）：`AcpEntryMessage.Kind = "permission"`，里面
`Permission{Title, Detail, Options[{Id,Label,Detail}]}`，`Detail` 是 `allow_once/allow_always/reject_once/reject_always`。
设备点一个选项 → `acp/respond{entryId, optionId}`。

## 二、代理怎么做的

不重写加密和帧，直接复用 Octopus 自己的两个库：

```
Octopus.Remote        → DeviceIdentity / SecureChannel / 帧 / RemoteConnection / RelayHostLink / RelaySession
Octopus.Remote.Host   → RemoteHostService（监听、握手、配对、方法分派）+ IHostWorkspace（要实现的唯一接口）
```

于是代理只需实现 `IHostWorkspace`：

| 概念 | CodeBuddy IDE 侧 | 实现位置 |
| --- | --- | --- |
| 项目 | IDE 工作区目录 | `ListProjectsAsync` |
| 会话 item | IDE 里的对话（`conversation/list`） | `ListItemsAsync` |
| 智能体 | CodeBuddy 本体 | `ListAgentsAsync` |
| 对话快照/增量 | `/api/transcript` + 轮询 diff | `AttachConversationAsync` + `ConversationAttachment` |
| 发提示 | `POST /api/prompt` | `PromptAsync` |
| 审批 | `pendingPermissions` → 权限条目；回应 `POST /api/respond` | `RespondAsync` / `ListPendingApprovalsAsync` |
| 停止 | `POST /api/cancel` | `CancelTurnAsync` |
| 文件 | 工作区内真实 FS | `Resolve/List/Read/Write/…` |
| 终端、Git、Bot、SSH、分支工作区 | 没有 | 明确抛 `NotAllowed`/`MethodNotFound` |

IDE 那一侧由 `ide-bridge/ide-signal.mjs` 承担（命名管道 + JSON-RPC，令牌在 `~/.codebuddy/ide-acp/<pid>.json`），
代理只跟它的本地 HTTP 控制口说话，所以 IDE 换了实例/令牌也不影响代理。

## 三、跑起来

```powershell
# 1) IDE 桥接（读 ~/.codebuddy/ide-acp/<pid>.json，自动挑 cwd 匹配的实例）
node ide-bridge\ide-signal.mjs --cwd F:\github\testcode --port 5271

# 2) 代理（局域网）
dotnet run --project octopus-proxy\Octopus.CodeBuddyProxy -- --ide http://127.0.0.1:5271 --lan 47600

# 3) 走 Octopus 服务器（会打印浏览器登录地址）
dotnet run --project octopus-proxy\Octopus.CodeBuddyProxy -- --ide http://127.0.0.1:5271 --relay https://octoterm.si

# 4) 用官方客户端栈当“设备”自测
dotnet run --project octopus-proxy\ProxyProbe -- ws://127.0.0.1:47600 "只回复四个字：代理连通"
```

`--trust-all` 让局域网配对免人工确认（只在本机调试用）；正式用 `--password ABCD-EFGH` 或六位 SAS 比对。

## 四、实测结果

在 `F:\github\testcode` 的那个 IDE 实例上，用 **Octopus 官方客户端库**（`RemoteHostClient` + `SecureChannel` + 配对）连接：

| 项 | 结果 |
| --- | --- |
| 配对 + 握手 + `host/info` | ✅ host 名 `CodeBuddy IDE`，系统 `windows` |
| `project/list` | ✅ `codebuddy-ide` → `f:\github\testcode` |
| `item/list` | ✅ 对话作为 `kind=agent, surface=gui` 的 item |
| `agent/catalog` | ✅ `CodeBuddy (acp=True)` |
| `acp/attach` | ✅ 拿到 IDE 里真实历史（10~16 条），`state=ready` |
| `acp/prompt` | ✅ 提示词进了 IDE，IDE 里真的执行了 |
| `acp/update` 推送 | ✅ 用户消息、助手逐字回复实时推回（`↑ assistant 最终验证通过`） |

未实测：`acp/respond` 的真实点击（这个 IDE 实例把安全确认全关了，没有 pending 权限可点；映射已按 `entryId = "perm:<requestId>"` 实现）、中继模式（需要账号在浏览器里确认一次）。

## 五、已知限制

1. **一个代理只跟一个对话**：`ide-signal` 同一时刻只订阅一个 conversation，切换 item 会重新 attach。
   多对话并发要改成按 conversationId 分订阅（IDE 端 `subscriptionId` 最多 8 条）。
2. **轮询而非推送**：`ConversationAttachment` 每 600ms 拉一次，延迟可接受但没有 SSE 顺滑。
   改成 ide-signal 的 `/api/stream` 即可。
3. **审批语义**：IDE 的 `permission/respond` 用 `optionId`，Octopus 用 `entryId + optionId`，
   代理用 `perm:` 前缀做映射；`allow_always` 等选项原样透传。
4. **只读的部分**：不改对话标题、不删对话、不建对话（IDE 没暴露这些命令）。
5. **安全**：`--trust-all` 等于对局域网开门；代理的权限等于「能用 IDE 的人」，别把它暴露到公网。
