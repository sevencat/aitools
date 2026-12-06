# ide-bridge：直接对接 CodeBuddy IDE 本体

不用 hooks、不用 CLI、不用 ACP 适配器：IDE 的扩展宿主每个窗口都会开一条本地管道，
本目录的程序连上它，就能实时拿到会话消息、工具调用，并能远程点通过/拒绝。

## 一、令牌在哪（本机读取方式）

`C:\Users\<你>\.codebuddy\ide-acp\<pid>.json`，每个 IDE 实例一份，启动时写入：

```json
{
  "socket": "\\\\.\\pipe\\codebuddy-cli-bridge-1175789a-7b5c-4f98-8b9d-54e2213bf576",
  "token": "db77381a-f98d-42f7-ae4d-b4e64fcfb932",
  "cwd": "f:\\github\\testcode",
  "pid": 20288,
  "updatedAt": 1796512993908
}
```

- `socket`：Windows 命名管道（macOS/Linux 是 `cb-cli-*/b.sock`）。
- `token`：每次 IDE 启动随机生成，只在这条管道上做固定时间比较校验。
- `cwd`：该实例当前工作区，用它挑实例最可靠；`pid` 可变，重启就换。
- 每个窗口（`window1`/`window2`）各有一条，互不相同。

列出本机所有实例：

```powershell
node ide-bridge\probe.mjs --list
```

## 二、管道上的协议

源码位置：`E:\program\codebuddy\resources\app\out\vs\code\node\codebuddyNativeChatWorker\index.js`
里的 `TerminalBridgeServer`。换行分隔的 JSON-RPC 2.0，8MB 帧上限，未在 10 秒内初始化会被断开。

**客户端 → IDE**

| 方法 | 参数 | 作用 |
| --- | --- | --- |
| `bridge/initialize` | `{token, protocolVersion:1, client:{name, version?, kind?}}` | 必须第一个发；令牌错返回 `-32001` |
| `conversation/list` | `{limit?}` | 返回 `{conversations:[{conversationId,title,updatedAt}], activeConversationId}` |
| `conversation/attach` | `{conversationId}` | 返回 `{subscriptionId, snapshot:{messages, state}}`，一条连接最多 8 个 |
| `conversation/detach` | `{subscriptionId}` | 退订 |
| `conversation/create` / `fork` / `rewind` / `compact` | 见源码 | 会话管理 |
| `prompt/submit` | `{conversationId, prompt, intent?}` | 发消息（`intent` 可 `queue`/`steer`） |
| `prompt/cancel` | `{conversationId}` | 停止本轮 |
| **`permission/respond`** | `{conversationId, requestId, optionId}` | **远程点通过/拒绝** |
| `question/respond` | `{conversationId, requestId, answers}` | 回答提问卡片 |
| `config/get` / `config/set` | `{conversationId, patch}` | 模型 / 模式 / 权限模式 |

**IDE → 客户端（推送）**

- `conversation/messages`：`{subscriptionId, conversationId, epoch, revision, ops, ids, state, reset?}`
  `ops` 为消息增量；`reset` 表示订阅方要整体重放。
- `conversation/state`：只带状态（无消息变化时）。

**消息与审批的形状**（与 IDE 内部结构一致）

```
message      = { id, messageType: "user"|"assistant"|"tool"|..., content }
content      = string | [ {type:"text"|"reasoning", text} | {type:"tool-call", tool:{id,name,title,status,args}} ]

state        = { activityState, hasInflight, pendingPermissions?, pendingQuestion?, error? }
pendingPermissions = [ { requestId, title, options:[ {id, label, kind} ] } ]
  kind: allow_once | allow_always | reject_once | reject_always
pendingQuestion    = { requestId, title?, questions:[ {id, question, options, multiSelect?} ] }
```

即：**通过 = 取 `kind==="allow_once"` 的 `id`，拒绝 = 取 `kind==="reject_once"` 的 `id`**，
把它作为 `optionId` 回给 `permission/respond`。

## 三、程序

### `probe.mjs` — 只读探针

只做 `initialize → list → attach`，把收到的推送打印出来，不发消息、不审批。

```powershell
node ide-bridge\probe.mjs --list
node ide-bridge\probe.mjs --cwd F:\github\testcode --seconds 20
node ide-bridge\probe.mjs --pid 20288 --raw
```

### `ide-signal.mjs` — 守护进程 + 本地控制口

连上指定工作区的 IDE 实例，把事件规范化后输出，并起一个只监听 127.0.0.1 的 HTTP 控制口。

```powershell
node ide-bridge\ide-signal.mjs --cwd F:\github\testcode
node ide-bridge\ide-signal.mjs --cwd F:\github\testcode --webhook http://127.0.0.1:5170/api/bridge/event
node ide-bridge\ide-signal.mjs --cwd F:\github\testcode --out events.jsonl --port 5271 --quiet
```

事件（每行一个 JSON，字段 `at/type/conversationId/...`）：
`bridge.connected`、`bridge.disconnected`、`conversation.attached`、`message`、`message.delta`、
`state`、`permission.requested`、`permission.responded`、`question.requested`、`question.responded`、
`prompt.submitted`、`config.changed`。

控制口：

| 方法 | 路径 | 作用 |
| --- | --- | --- |
| GET | `/api/state` | 连接状态、会话、activity、待审批、最近 50 条事件 |
| GET | `/api/events?limit=` | 事件缓冲 |
| GET | `/api/instances` | 本机所有 ide-acp 实例（不含令牌） |
| POST | `/api/respond` | `{requestId?, approve}` 或 `{requestId, optionId}` |
| POST | `/api/question` | `{requestId, answers}` |
| POST | `/api/prompt` | `{prompt, intent?}` |
| POST | `/api/cancel` | 停止本轮 |
| GET/POST | `/api/config` | 读 / 改 `modelId`、`mode`、`permissionMode`、`effort` |

断线自动重连（3 秒），每次重连都重新读 `<pid>.json`，所以 IDE 重启换了令牌也能接上。

## 四、实测记录（F:\github\testcode，pid 20288）

| 项 | 结果 |
| --- | --- |
| 用 `ide-acp/<pid>.json` 的令牌初始化 | ✅ `protocolVersion=1`，workspace `{productName:"CodeBuddy CN", folder:"f:\\github\\testcode"}` |
| 会话列表 / attach | ✅ 拿到 `84e2de90-…`，`subscriptionId` 有效 |
| 实时消息 | ✅ 用户消息、助手逐字输出、`activity → completed` 全部即时到达 |
| 工具调用 | ✅ `PowerShell {command:"whoami"}`，状态 `pending → executed`，输出也在消息里 |
| 发消息 | ✅ `prompt/submit` 正常，返回 `requestId` |
| 配置读写 | ✅ 读到 `permissionMode:"default"`，能改 `mode` |
| 审批请求 | ⚠️ 未触发：这台 IDE 的安全分类基本都关了（`codingcopilot.disabledSecurityCategories` 含 injection/scriptExec/powershell/fileDelete/gitOps），命令沙箱规则也是空的，所以读 `~/.ssh/known_hosts`、执行 `whoami` 都没问。协议里 `permission/respond` 的字段与映射已在代码层确认，但没有真实请求可点。 |

想在测试实例上看到审批卡片：在 IDE 的安全中心打开对应的确认项（或把 `codingcopilot.disabledSecurityCategories` 里某一项去掉），再让 AI 做那类操作，`/api/state` 的 `pendingPermissions` 就会出现。

## 五、安全边界

- 这条管道的权限等同于「以你的身份操作 IDE」：能发消息、能代替你点通过。令牌文件只有当前用户可读，任何同用户进程都能用，别再复制出去。
- 控制口只绑 `127.0.0.1`，没有对外认证；要跨机用请走 SSH 隧道。
- `permission/respond` 一旦被滥用等于替你批准工具执行，所以远程审批应该配令牌 + 只读转发，别直接把这个端口暴露出去。
