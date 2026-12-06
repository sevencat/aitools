# octopus-bridge：把 CodeBuddy 的事件按 Octopus 的协议送出去

对 `F:\github\aitools\Octopus-1.0.3026` 的协议做了代码级分析，并做出可运行的原型：
**CodeBuddy hook → 复刻的信封 → 复刻的 SignalHub → 远端**。

## 一、可行性结论

| 想做的事 | 可行性 | 依据 |
| --- | --- | --- |
| 让 CodeBuddy 产出与 Octopus 完全相同的信号信封 | ✅ 完全可以 | 线上格式、校验规则、超时/节流策略全部在 `Octopus.SignalForwarder` + `SignalHub` 里写死且可读 |
| 自己扮演 SignalHub 接收这些信号 | ✅ 已实现 | 见本目录 `signal-hub.mjs`，规则逐条对齐 |
| 把这些信号推进**别人正在运行的 Octopus** | ❌ 不行（不改它） | 令牌是每次运行随机生成、只通过环境变量交给它启动的 agent（`SignalHub.Start` 用 `RandomNumberGenerator.GetBytes(32)`，`Accept` 做固定时间比较）；agent 还必须在它的 Catalog 里声明过通道 |
| 让 Octopus 自己承载 CodeBuddy，再用它的远程 | ⚠️ 可行，需两处补齐 | 加一个 `codebuddy.agent.json`（已给），并确认 CodeBuddy CLI 的 ACP 启动参数；hooks 由我们写进 `.codebuddy/settings.json` |
| 复刻它的**远程**一段（配对 + 安全通道 + 帧 + ACP） | ⚠️ 能做但重 | P-256 ECDH/ECDSA + HKDF + AES-GCM 记录层、配对/口令/SAS、6 字节帧、几十个 `method`；且对端必须是自己的客户端，因为对方的云中继要账号令牌 |

一句话：**本地信号这一段，协议是「可照抄」的，已经跑通；远程这一段，协议是「可照抄但对端不可借用」的，自己两端都实现才成立。**

## 二、Octopus 的协议分层（代码依据）

### 第 1 层：agent 挂载（本地）

Octopus 不抓包、不只读日志，而是**改写 agent 自己的扩展点**，把 hook 指向它的转发器：

- 声明式定义（`src/Octopus.Agents/Catalog/claude.json`）：`signals.channels` 描述「哪个事件 → 哪个通道」，`signals.attach` 描述用哪些参数/环境变量把钩子挂上。
- 生成配置（`SignalAttachContent`）：比如 Claude 的 `hooks/hooks.json`，每个 handler 就是
  `octopus-signal hook --agent claude --channel prompt-submit`。
- 还有一条 JS 版模板（`SignalAttachContent.OpenCodePluginTemplate`），把信封格式写成注释，说明这就是对外契约。

### 第 2 层：信号信封（本地 IPC）

一个连接只发一个 UTF-8 JSON，字段固定（`SignalEnvelope.cs:14`）：

```json
{ "v": 1, "token": "…", "item": "…", "agent": "claude", "channel": "stop",
  "account": "…", "link": "…", "ts": 1796512762522, "payload": "<原样字符串>" }
```

- `payload` 是 agent 自己的 JSON 原文，转成字符串塞进来——Octopus 不解包，转给插件/状态灯。
- 传输：Windows 命名管道 `\\.\pipe\octopus-signal-<32hex>`，macOS/Linux Unix domain socket（`SignalTransport.cs`、`SignalHub.StartSocket`）。
- 时序：stdin 最多读 2 秒 / 8MB（`Forwarder.ReadPayloadAsync`），发送 150ms 就放弃（`Forwarder.SendTimeout`），失败静默——**绝不拖住 agent**。
- 节流：同 `(item, channel, payload)` 在 `--min-interval` 内不重发（`SignalThrottle`）。
- 回复：`hook` 模式把 `--reply` 原样写到 stdout（`Forwarder.cs:59`），所以接了钩子也不改变 agent 的权限语义。

### 第 3 层：接收端校验（`SignalHub.Accept`）

四条同时满足才算数，否则计数 `_dropped` 直接丢：

1. 是单个 JSON 对象、没有尾随内容、`v == 1`；
2. `token` 与本进程生成的 32 字节令牌固定时间比较相等；
3. `agent` 在 Catalog 里；
4. `channel` 在该 agent 的 `signals.channels` 里。

### 第 4 层：远程（device ↔ host）

这一层才是「透传到远方」：

- 传输：WebSocket `GET /octopus/v1`（`WebSocketTransport.Path`，二进制消息，一条消息一帧）；或中继 `wss://<relay>/v1/tunnel/{tunnel}?role=host|device` + `Authorization: Bearer <token>`（`RelayClient` 763 行）；另有 QUIC、WebRTC P2P 作为迁移通道。
- 安全通道（`SecureChannel`）：Hello 0x01 / Reply 0x02 / Reveal 0x03 / Result 0x04 握手，P-256 身份签名 + 临时 ECDH，HKDF-SHA256 派生双向前缀不同的 AES-GCM 密钥；配对靠六位 SAS 或主机访问口令。
- 帧（`Frames.cs`）：6 字节头 `type(1) flags(1) channel(u32 LE)`，类型有 Request 0x01 / Response 0x02 / Notification 0x03 / Ping / Output / Input / Ack / Snapshot / Stream*。
- 消息（`RemoteConnection.cs:143`）：`{"id":<int>,"method":"…","params":{…}}`，事件无 `id`。方法名形如 `host/info`、`session/attach`、`fs/*`、`git/call`、`acp/attach`、`acp/update`、`acp/permission`、`acp/respond`——**远程看到 AI 对话、远程点批准，走的是 ACP 这一组**。

## 三、本目录做了什么

| 文件 | 作用 |
| --- | --- |
| `cb-signal.mjs` | CodeBuddy 版 `octopus-signal`：stdin → 信封 → 命名管道/UDS；2 秒读、150ms 发、节流、`--reply` 原样回吐 |
| `signal-hub.mjs` | 复刻的接收端：严格解析、令牌固定时间比较、agent/通道白名单、丢弃计数；`--out` 落 JSONL，`--forward ws://…` 用 Octopus 帧格式转发（Notification + `{"method":"signal/agent","params":信封}`） |
| `codebuddy.agent.json` | 可直接放进 Octopus `Catalog/` 的 agent 定义：7 个 hook 通道 + 状态灯映射 + ACP 占位 |
| `install-hooks.ps1` | 合并写入 `<目标>/.codebuddy/settings.json`，7 个事件各指向一个通道，幂等、可 `-Remove` |
| `selftest.mjs` | 14 项自测：正常信封、通道名、payload 原样、item、v=1、无 `--reply` 不输出、耗时、`--reply`、错误令牌、未声明通道、v≠1、未登记 agent、无端点静默退出 |

### 跑起来

```powershell
# 1) 起接收端（打印 endpoint/token，并写入 ~/.octopus-signal/state.json）
node octopus-bridge/signal-hub.mjs --out signals.jsonl

# 2) 给项目装 hooks（另开一个终端）
.\octopus-bridge\install-hooks.ps1 -Target .

# 3) 重启 CodeBuddy 会话，然后随便让 AI 说句话
```

转发器取端点/令牌的顺序：`OCTOPUS_SIGNAL_ENDPOINT` / `OCTOPUS_SIGNAL_TOKEN`（Octopus 启动 agent 时注入的那对）→ `CB_SIGNAL_STATE` → `~/.octopus-signal/state.json`。后两条是为了没有 Octopus 时也能独立跑，是本项目与本家实现**唯一**的偏离。

### 自测

```powershell
node octopus-bridge/selftest.mjs
```

实测：真实 hook 调用 264ms 返回（含 node 启动），信封落盘、通道、payload 全部正确；错误令牌 / 未声明通道 / 未登记 agent / v≠1 全部被丢弃。

## 四、三条落地路线

**A. 只用信号层（本次已交付）**
够用场景：远程看「谁在干活 / 在等授权 / 干完了」，配合插件把 payload 里的工具名、文件路径提取出来做通知。优点是零侵入、失败静默、不影响 CodeBuddy 行为；缺点是只有事件，没有 diff 和完整对话。

**B. 让 Octopus 自己承载 CodeBuddy（推荐，若目标是「用 Octopus 的远程」）**
1. 把 `codebuddy.agent.json` 放进 `src/Octopus.Agents/Catalog/`；
2. 确认 CodeBuddy CLI 的 ACP 启动参数，填进 `acp.args`（`buddy --acp` / `codebuddy acp` 之类）；
3. hooks 用 `install-hooks.ps1` 写进项目，或者给 `SignalAttachPlanner` 加一个 `codebuddy` 方言（它现在只认 claude/qoder/grok/opencode/agy/copilot/cursor 这几家的配置文件格式）。

这样 CodeBuddy 跑在 Octopus 的终端/工作区里，**远程、配对、审批全部白拿**，因为走的是它自己的 ACP 与安全通道。

**C. 复刻远程段（不推荐先做）**
要把 `SecureChannel` + `FrameCodec` + `RemoteConnection` + `acp/*` 全部实现一遍，才有机会和自己的客户端互通；对接它自家的中继还要账号令牌。工作量以周计，而收益和第 B 条重叠。

## 五、和仓库里 CB Remote Desk 的关系

两者互补，不冲突：

- `server/` + `hooks/`（CB Remote Desk）：CodeBuddy hook **阻塞等待**网页决定，能看 diff、能点通过/拒绝——这是「审代码」。
- `octopus-bridge/`：把事件按 Octopus 的信封**非阻塞**送出去，形成 agent 状态流——这是「看状态」，也是接进 Octopus 生态的入口。

两者都需要往 `.codebuddy/settings.json` 里加 hook，`PreToolUse` 上会叠加：CB Remote Desk 负责拦截，octopus-bridge 只负责上报，互不影响（前者输出决策 JSON，后者不输出）。
