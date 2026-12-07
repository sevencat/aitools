# CodeBuddy Desk

一个 MewUI 写的窗口程序：管本机所有 CodeBuddy IDE 窗口，并把它们作为一台 Octopus host 暴露出去。

```
CodeBuddy IDE 窗口 A ─┐
CodeBuddy IDE 窗口 B ─┼─ 命名管道(JSON-RPC) ─→ CodeBuddyDesk ─┬─ 界面（MewUI）
CodeBuddy IDE 窗口 C ─┘                                      └─ Octopus host（SecureChannel）
```

窗口里能做的事：

- **每个 IDE 实例一个标签页**（标签名 = 工作区目录名 + pid，有待审批时带 `⚠` 计数）；
- 页内是该实例的会话列表、历史消息与实时增量，标签页控件复用，切页不丢输入与选中；
- 有权限确认时显示「通过（一次）/ 通过（总是）/ 拒绝」，点了直接落到那个 IDE 窗口；
- 发消息、停止当前回合；
- 一键启动 Octopus host：设备用 `ws://<你的IP>:47800` 配对后，能在 Octopus 客户端里看到同样的对话并远程审批；
- **一键连中继**：host 注册到 `https://octoterm.si`，手机端登录同一账号后跨网络也能看到这台机器；
- **扫码配对**：点「扫码」直接出二维码，内容是官方格式的 `octopus://pair?v=1&id=…&fp=…&t=…&n=…&a=…`。

## 手机怎么连（扫码 / octopus://pair 链接）

工具栏点「扫码」，**弹出一个对话框**显示二维码与完整链接：

- 二维码由 **Octopus 自己的 `QrCodeEncoder`** 生成（`Octopus.Remote/Security/QrCode.cs`），纠错级别 Medium，
  每个模块按整数像素放大，位图尺寸与显示尺寸完全一致，不会因插值模糊扫不出来；
- 链接用 **Octopus 自己的 `PairingLink`** 拼装，字段与官方桌面版一致：

  ```
  octopus://pair?v=1&id=<host 设备 id>&fp=<公钥 SHA-256, base64url>&t=<一次性令牌>&n=<名字>&a=<地址>…
  ```

- 链接里带的地址：**中继在线时先放 `octopus-relay://<deviceId>`**（手机在任何网络都能连），
  然后是本机各局域网地址 `ws://<ip>:47800`（最多 4 个，优先有网关的网卡）。

令牌是一次性的：某台手机配对成功后，旧的二维码就失效，点「换个二维码」会换新令牌重新出图。
`OpenPairing` 会拒绝正在等待确认的设备，所以刷新逻辑只在配对窗口没开时才重开窗口，否则只换令牌。

## 配置文件都在 exe 同目录

所有配置、密钥、日志都放在 **exe 所在目录**，整个文件夹拷走就能用：

| 文件 | 内容 |
| --- | --- |
| `settings.json` | 设备标识 `displayName`（缺省 `cbd-<机器名>`） |
| `device-key.json` | 本机设备密钥（P-256 私钥），决定设备 id；**删了就等于换一台机器** |
| `devices.json` | 已配对的设备（只有对方公钥） |
| `relay-session.json` | 中继登录态（刷新令牌），登录过一次后自动续期 |
| `*.log` | 自检输出与 `crash.log` |

例外只有一种：**exe 目录不可写**（装在 `Program Files`、只读介质等）时回退到
`%LOCALAPPDATA%\CodeBuddyDesk`，状态行会把实际路径写出来。判断方式是启动时真写一个探测文件再删掉，
比查目录属性可靠。

老版本曾把配置放在 `%LOCALAPPDATA%\CodeBuddyDesk`：首次在新位置启动会**自动复制缺失的文件过来**
（旧文件保留不删）。这样 `device-key.json` 不变、设备 id 不变，手机端已配对的记录继续有效。

工具栏的「打开配置目录」可以直接在资源管理器里打开这个文件夹。

默认窗口 **430×880**，手机竖屏那种比例（可拉伸）：

```
┌──────────────────────────────┐
│ 刷新 启动主机 连中继 扫码 更多 │  ← 工具栏，一行五个短按钮
│ 实例 3 · 客户端 1             │
│ 主机：运行中 · 端口 47800      │  ← 状态行，窄窗口只留结论
│ 中继：已上线（手机可连）        │
│ 配对请求：六位码 123456 [允许] │
├──────────────────────────────┤
│ [aitools] [KernWms]           │  ← 外层：每个 IDE 实例一个 tab
│  ● 已连接 · f:\github\aitools  │
│ ┌[会话A][会话B][会话C]────────┐│  ← 内层：实例内的会话各占一个 tab
│ │你                          ││
│ │问题…                        ││
│ │────────────────────────────││  ← 段与段之间有分隔线
│ │CodeBuddy                   ││
│ │回答…                        ││
│ └────────────────────────────┘│
│  [输入框……………………………]      │  ← 贴底
│  [发送] [停止]                 │
└──────────────────────────────┘
```

布局要点：

- 整窗用 `DockPanel`：工具栏与状态行 `Dock.Top`，标签页作为最后一个子元素吃掉剩余高度；
- **两层标签页**：外层是 IDE 实例，内层是该实例的会话（`TabControl` 套 `TabControl`）。
  每个会话页自带一个 `ScrollViewer`，切会话时滚动位置天然独立；
- 给会话 tab 设 `SelectedIndex` 时用 `SuppressSelection` 挡住 `SelectionChanged`，否则程序化切换会反过来
  再触发一次刷新，形成回环；
- 每页内部也是 `DockPanel`：状态行 `Dock.Top`、输入框 `Dock.Bottom`、会话标签页填满；
- **消息之间插 `Separator`**（`Orientation.Vertical` 画横线），一眼能看出段落边界；
- 工具栏只留常用五个按钮（短标签），`标识 / 中继设置 / 配置目录 / 退出` 收进「更多」对话框，
  避免窄窗口里挤成竖排；
- 二维码、中继登录、设置等弹窗宽度统一在 420~460，与主窗口同一档。

二维码不占主窗口空间，点「扫码」弹**独立对话框**（`Window.ShowDialog(owner)`），可「换个二维码」或关闭。

> 自检时要连弹窗一起看，加 `--hold`：程序不自动退出，弹窗也改成非模态（`DeskWindow.NonModalDialogs`），
> 既不会被模态循环卡住，也不会自己关掉。见「自检」一节。

## 排障：崩溃与异常日志

所有日志在 **exe 同目录的 `log.txt`**（超过 2 MB 自动轮转成 `log.1.txt`）。
致命错误额外写一份 `crash.log`，一眼能看出是硬崩。

每条记录都带 `时间(毫秒) / 级别 / 线程 id / 阶段`，异常还会打印类型、消息、**文件:行号**、
完整堆栈与全部内部异常（`AggregateException` 会摊平）。文件头有启动时间、版本、exe 路径与运行时。

三个异常入口全部挂钩子（缺一个就漏一类"偶发崩溃"）：

| 钩子 | 拦什么 | 处理 |
| --- | --- | --- |
| `Application.DispatcherUnhandledException` | **UI 线程与定时器**里抛的 | 记日志 + `Handled = true`，继续运行 |
| `TaskScheduler.UnobservedTaskException` | 即发即忘的 Task 里抛的 | 记日志 + `SetObserved()` |
| `AppDomain.UnhandledException` | 其它线程，进程将终止 | 记日志（FATAL） |

另外两处主动兜底：

- 250ms 的界面刷新走 `SafeRefresh()`，单次失败只记日志，不会让窗口消失；
- 所有 `_ = XxxAsync()` 形式的按钮回调改成 `AppLog.Run("阶段", ...)` —— 这类异常以前没人接，
  会直接以"程序突然没了"的形式出现。

已知埋点：`host` / `host-watch` / `relay` / `relay-connect` / `relay-keepfresh` / `ide-connect[pid]` /
`acp-poll` / `scan` / `refresh` / `ui` / `task` / `unhandled`。

## 启动时自动开主机 + 连中继

默认开启：程序起来后自动「启动主机」，然后尝试连中继。

**自动连中继有个硬约束：不能有人工环节。** 满足其一才会自动连：

| 条件 | 行为 |
| --- | --- |
| 没登录过、也没配访问密钥 | 只开主机，状态行提示「未登录（点「连中继」登录一次，之后启动会自动连）」 |
| 本地已有 `relay-session.json` 登录态 | **自动连**，复用令牌，无需浏览器 |
| 配了访问密钥（自建中继） | **自动连**，用密钥换令牌，无需浏览器 |

实现上给 `ConnectRelayAsync` 加了 `autoOnly` 参数：为 true 时若没有可用登录态就直接返回，
**绝不发起设备码登录**——否则每次开机都会弹出一个等着人确认的浏览器窗口，很烦人。
这种「未登录」也不再算失败（不写 ERROR、状态不显示"失败"），只记一条 INFO。

开关在「更多」里（`settings.json` 的 `autoStart`，缺省 `true`）。

```json
{
  "displayName": "cbd-DESKTOP-272I8QA",
  "relayUrl": "",
  "relayAccessKey": "",
  "autoStart": true,
  "autoContinue": false
}
```

## 空闲时自动继续（bd ready 有任务就催一句）

**默认关闭**，在「更多」里打开（`settings.json` 的 `autoContinue`）。

打开后每 5 秒评估一次：某个实例的当前会话空闲了、而它工作目录里的 `bd ready` 还有任务，
就替用户发一句「继续 …」。发送走的就是「发送」按钮那条 `prompt/submit`，没有第二条通道。

**前提**：实例的工作目录下必须有 `.beads`。`bd` 是**按工作区**的 —— 同一个命令在不同 cwd 看到的
是完全不同的库，所以驱动只能对着 `instance.Cwd` 跑，不能对着 Desk 自己的目录跑。

判定条件（全部满足才发）：

| 条件 | 说明 |
| --- | --- |
| 没有 inflight | `hasInflight == false` |
| 没有待审批 | 有审批时发指令只会被卡住 |
| 最后一条不是用户消息 | 否则说明上一句还没被回答，再发只会堆积 |
| 连续空闲 ≥ 20 秒 | 避开两次回复之间的间隙 |
| `bd ready` 非空 | 且能解析出 JSON 数组 |

四道保护（自动驱动编码 agent 是会烧 token、也可能改错文件的，这些不是可选）：

| 保护 | 行为 |
| --- | --- |
| 冷却 | 两次催促至少间隔 45 秒 |
| 每小时上限 | 最多 10 次，到点停止 |
| 同批任务重复保护 | 同一批 ready 任务催 3 次、agent 仍回到空闲且任务没变 → 停止，等 `bd ready` 变化 |
| 重入保护 | 上一轮还没返回（发指令最长 15 秒）时不再进入，避免重复发送 |

读 `bd` 的几个现实坑（都在 `BeadsReady` 里处理了）：

- 数据库不可达时 `bd ready --json` **stdout 仍输出 `[]`、但退出码非 0** → 判断只看解析出的数组内容，
  不看退出码；仅有空结果且退出码非 0 时把 stderr 的原因带到界面（「bd：Dolt server unreachable…」）；
- deprecation 警告走 stderr，不能混进 JSON 解析；
- 命令 10 秒超时并杀进程树，避免把界面刷新拖死；
- 结果缓存 12 秒，不会每 5 秒起一个进程；
- 解析失败 / 目录不存在 / PATH 里没有 `bd` → 一律返回空并记原因，**绝不因为读不出来就去催 agent**。

一个反直觉的实现细节：agent 从空闲变成工作中时**不能**清零「同批已催次数」。否则
「催一次 → 干一下 → 又空闲 → 再催」会永远循环，重复保护形同不存在。只有 `bd ready` 的内容变了
（signature 变化）才重置计数；人手动点「发送」也会重置（`Forget`）。

## 提问卡片（IDE 里「选 A/B/C」那种）

CodeBuddy 有时不是让你审批，而是**问你选哪个**（方案 A / B / C、要不要一起改文档……）。
这是和审批**完全独立的第二套机制**，早期 Desk 只解析了 `pendingPermissions`，所以这类提问
在终端界面上完全不显示，agent 就那样一直卡着。

协议（IDE 侧 `qns`/`Ons` 生成）：

```
state.pendingQuestion = {
  requestId,                        // 就是 IDE 内部的 toolCallId
  title?,                           // 卡片标题
  questions: [ { id, question, options: string[], multiSelect? } ]
}
```

关键点：**`options` 是纯字符串数组**（IDE 侧就是这么过滤的：`options.filter(a => typeof a == "string")`），
不是 `{id,label}` 对象。回答时把字符串原样回给服务端。

回答通道与审批不同：

| | 审批 | 提问 |
| --- | --- | --- |
| 方法 | `permission/respond` | `question/respond` |
| 参数 | `{conversationId, requestId, optionId}` | `{conversationId, requestId, answers}` |
| 答案 | 选项的 `id` | `{问题id: "选项字符串"}`，多选为 `{问题id: ["a","b"]}` |

界面上的三种形态（`DeskWindow.QuestionView`）：

| questions 里的形态 | 渲染 |
| --- | --- |
| 有 options、非多选 | 每个选项一个按钮，标 **A. / B. / C.**，点一下立刻作答 |
| 有 options、`multiSelect: true` | 按钮当开关（选中加 ✔），再点「提交选择」 |
| `options` 为空 | 一个输入框 + 「提交」，自由回答 |

顺带处理的两件事：

- 提问也算「在等人」：会话 tab 上显示 `⚠N`（与审批数量合并计算），并且**自动继续会因此停下**
  （`ConversationSnapshot.Waiting` 现在同时覆盖 `Pending` 与 `OpenQuestions`）；
- 出站报文改用 `UnsafeRelaxedJsonEscaping`（`IdeConnection.OutboundJson`）：默认编码器会把中文
  写成 `\u65B9\u6848`，协议上虽然等价，但抓包和日志里完全没法看。

`--questioncheck` 用真实形状验证解析（含 id 缺失补 `q-0`、options 里混入非字符串被丢弃），
`--tabcheck` 里会注入一个 3 选项提问，确认界面上出现「❓ 需要你选择」与 4 个按钮（3 个选项 + 提交）。

## 崩溃自动重启

进程因**未处理异常**终止时，自动拉起一个新的自己（正常关闭窗口不会重启）。

只在真正会终止进程的路径上触发：

| 路径 | 是否重启 |
| --- | --- |
| `AppDomain.UnhandledException`（后台线程崩溃） | ✅ 重启 |
| `Application.Run` 抛出 | ✅ 重启后再抛出 |
| `DispatcherUnhandledException`（UI 线程） | ❌ 不重启——已被拦截，程序继续跑 |
| 关窗口 / 主动退出 | ❌ 不重启，并清零计数 |
| 自检模式（`--xxxcheck`） | ❌ 不重启，否则会掩盖真实失败 |

**三道保险**（缺一个就会把坏事放大）：

1. **熔断**：5 分钟内连续崩到 3 次就停手并写 FATAL 日志。没有它，"启动即崩"会变成无限重启把 CPU 烧光；
2. **健康重置**：稳定运行 60 秒就把计数清零。偶发崩溃不会慢慢攒到熔断；熔断状态下的进程同样会起这个定时器，
   所以用户修好环境后正常用一分钟，之后崩溃又能自动拉起，不必手动删状态文件；
3. **防重入**：多线程同时崩溃只重启一次（`Interlocked` 抢占）。

计数跨进程传递，存在 exe 同目录的 `restart-state.json`：

```json
{"Crashes":3,"FirstCrashAt":"2026-12-06T09:39:05.6227573+08:00"}
```

> 限制：只能覆盖托管异常崩溃。进程被任务管理器结束、或发生原生崩溃（栈溢出、AccessViolation）
> 时 `UnhandledException` 可能不被调用，这种情况不会重启。要做到那一步需要常驻守护进程，代价是双进程。

## 标识（服务器与手机端看到的设备名）

工具栏的「更多」里有「标识」输入框，缺省 **`cbd-<机器名>`**，例如 `cbd-DESKTOP-272I8QA`。

- 改完点「保存」立刻生效：下一次握手、下一张二维码都用新名字，不必重启 host；
- 存在 exe 同目录的 `settings.json` 的 `displayName`；
- 第一次运行就把缺省值落盘 —— 以后机器名变了也不会悄悄换掉服务器上认得的这台机器；
- 超过 64 个 UTF-8 字节按字符边界截断（DeviceDescription 的线上上限），输入空白回落到缺省值。

## 消息留 32 条，未审批的永久保留

`DeskModel.MaxMessagesPerConversation = 32`：每个对话只保留最近 **32** 条消息。

| 内容 | 规则 |
| --- | --- |
| 普通消息 | 只留最近 32 条，更早的连正文一起丢掉 |
| **未处理的审批 / 确认** | **永不删除**，且不占这 32 条的名额 |
| 已处理的审批 | 处理掉就不再保留（允许删除） |

实现要点：

- `Pending` 与 `Messages` 是两个独立列表，`Trim` 只裁 `Messages`，所以待审批的永远不会被消息挤掉
  （`--approvalcheck` 里灌 620 条消息验证过：消息裁到 32、pending 始终是 1）；
- 处理掉之后 `Pending` 里没有了，Octopus 端会收到 `acp/update` 的 `Removed` 把手机端的条目也删掉；
- 32 小于 `AcpLimits.SnapshotEntries`（40），所以 `acp/attach` 的快照不会被二次截断。

## 消息只显示有用的一行（过滤噪音）

ACP 的一条消息里其实混着三类块：`text`（正文）、`reasoning`（思考）、`tool-call`（工具调用）。
早先把它们摊成一坨、还把工具参数整段倒出来，手机上满屏都是：

```
[tool] Read (executed)
  file_path: f:\github\aitools\codebuddy-desk\CodeBuddyDesk\IdeConnection.cs
  limit: 30
  offset: 395
```

现在拆成片段（`MessagePart`），按类型各自渲染：

| 类型 | 显示成 |
| --- | --- |
| 正文 | 原样 |
| 思考 | 只留一行「· 深度思考」（不展开正文） |
| 工具调用 | 一行摘要，**参数一律不显示** |

工具摘要的映射规则（`MessageParts.DescribeTool`）：

| 工具 | 显示 |
| --- | --- |
| `Read` | `已读取 …\RelayClient.cs  L565-594`（offset+limit 换算成行区间） |
| `Edit` | `编辑 …\DeskWindow.cs  +34 -3`（新增/删除行数） |
| `Write` | `写入 …\Xxx.cs  +71` |
| `Grep` / `Glob` | `搜索 <pattern>  (路径)` / `查找 …` |
| `PowerShell` / `Bash` | `运行 <第一行命令>` |
| `Browser*` | `查看页面` / `点击元素` / `输入文本` / 读取控制台 / 查看网络 … |
| 不认识的工具 | 只显示工具名 |

另外三条防噪规则：

- 路径超过 46 字符压成「开头…文件名」，文件名始终保留；
- 命令先剥掉 `[Console]::OutputEncoding=…;` 这类编码样板，否则截断后只剩样板、真正的命令看不见；
- 连续重复的同一行只留一条（`深度思考`、`TaskCreate` 常连着来好几遍）；
- 没有任何片段、也不在输出的消息整条跳过，不会在屏幕上留一个空标题。

摘要强制单行（内部换行压成空格），避免一条工具调用把整个列表撑乱。
`--filtercheck` 用真实 ACP 样例验证：参数不泄漏、无 `\uXXXX`、无 JSON 花括号、行区间与 diff 都正确。

## 消息文本不乱码（刻意避开的坑）

> 工具参数现在完全不显示（见上一节），这条逃逸问题已随之一并消失。留着记录是因为
> 一旦有人把参数重新塞回界面，同样的坑会立刻复现。

早期版本用 `JsonNode.ToJsonString()` 拼工具参数，结果手机端显示成
`\u003CProject Sdk=\u0022Microsoft.NET.Sdk\u0022\u003E` —— 因为 `JsonSerializer` 默认编码器
会把 `<`、`"`、`&` **以及所有中文**转义成 `\uXXXX`。

现在改成把参数摊成普通文本：

```
[tool] Write (executed)
  file_path: f:\github\testcode\HelloWorld\HelloWorld.csproj
  content:
    <Project Sdk="Microsoft.NET.Sdk">
    ...
```

> 以下是**旧做法**（已废弃，仅作为踩坑记录）：参数虽然不再 JSON 转义，但仍然整段铺屏。

- 字符串值**原样输出**，不做 JSON 转义；
- 多行值换行缩进显示（文件内容就是这样）；
- 非字符串值（嵌套对象/数组）才序列化，且用 `UnsafeRelaxedJsonEscaping`，不再转义中文与尖括号；
- 单条总长超过 700 字符截断，避免一条消息过长。

## 两种连接方式（协议）

手机端有两种途径到这台电脑，**地址形式不同、走的链路不同，配对与握手完全一样**。

| | 局域网 | 中继（中转站） |
| --- | --- | --- |
| 地址 | `ws://<本机IP>:47800` | `octopus-relay://<设备 id>`（26 位） |
| 链路 | 直连本机监听端口 | 双方各自连服务端，服务端在中间转字节 |
| 前提 | 同一局域网 | 电脑与手机**登录同一账号** |
| 加密 | SecureChannel 端到端 | 同左（中继只搬运密文，看不到内容） |

中继的完整流程（`Octopus.Remote/Relay`）：

1. **登录**：`RelaySession` 向 `POST /v1/auth/...` 换令牌。官方中继用**设备码**：拿到 `设备码 + 验证地址`，
   人在浏览器里用同一账号确认，`CompleteSignInAsync` 轮询到 `SignedIn` 后把刷新令牌写进 `relay-session.json`。
   自建中继可以改用**访问密钥**直接换令牌，无需浏览器。
2. **注册**：`RelayHostLink` 连 `wss://<relay>/v1/host`，收 `challenge`（32 字节 nonce），
   用**设备私钥**签 `RegistrationHash(nonce)` 回 `register`，服务端回 `registered` 且 `deviceId` 必须一致。
   到这一步 `State = Online`，这台机器就出现在该账号的设备列表里。
3. **转发**：手机连 `v1/tunnel/{id}?role=device`，服务端给 host 发 `{"type":"connect","tunnel":…}`，
   host 去连 `v1/tunnel/{tunnel}?role=host`，然后把这个 transport 交给 `RemoteHostService.ServeAsync` ——
   **和中继、局域网来的连接走的是同一个入口**，所以后面的配对、安全通道、方法分派一行都不用改。
4. **保活**：访问令牌几分钟过期、刷新令牌 30 天不用作废，所以 `GetAsync` 每次重连都要新令牌，
   并且每 12 小时跑一次 `KeepFreshAsync`。

注意：

- **不要复用 Octopus 桌面版的登录态**：桌面版把 relay-session 存在凭据管理器里，刷新令牌只能消费一次，被这边用掉后桌面版下次刷新会被服务端判成"被盗"而强制退出。Desk 刻意用自己的一份（exe 同目录 `relay-session.json`）；
- 同一个设备 id 只能有一个 host 在线：两个进程抢注册会被服务端以 4409 顶掉，所以 Desk 在重连前会先 `StopRelayAsync`；
- 手机连进来时若要配对，窗口会显示六位码，点「允许」放行（`--relaycheck` 无人值守模式才会自动放行）。

## 手机看不到？先看这一条

Desk 默认只开局域网 host。**手机走的是 Octopus 服务器（中继），不是局域网**，所以必须点「连中继（手机可连）」：

1. 点按钮，程序会**自动打开浏览器**并弹出「中继登录」对话框，里面是验证地址和大字验证码；
2. 用**手机端同一个账号**在浏览器里确认（不是同一账号手机就永远看不到这台机器）；
3. 状态行变成 `中继：已上线 · 手机连 octopus-relay://<设备id>`，手机端刷新设备列表即可看到；
4. 跨网络也可以用「扫码」，中继在线时二维码里的地址就是 `octopus-relay://…`。

「更多 → 中继设置」里可以改中继地址（自建中继）和访问密钥（填了就不走浏览器）。

## 多实例是怎么支持的

**一个实例一条连接。** `IdeInstanceScanner` 扫出所有存活实例，每个实例建一个 `IdeConnection`；
每条连接做 `bridge/initialize → conversation/list → conversation/attach`，最多同时订阅 8 个对话。
事件按 `(pid, conversationId)` 归到 `DeskModel`，界面只读 `DeskModel.Snapshot()`。

**Octopus 那边每个实例是一个项目。** 项目 id 是 `ide:<pid>`，item id 是 `<pid>:<conversationId>`，
所以多开窗口不会撞 id。设备看到的项目名就是该 IDE 的工作区文件夹名。

## 协议要点（为什么不需要重写 Octopus）

| 层 | 用谁的实现 |
| --- | --- |
| IDE 本地管道、JSON-RPC、会话/审批 | 自己写（`IdeConnection`），协议见 `docs/desk-protocol.md` 第 1 节 |
| 设备身份、配对、访问密码、安全通道、帧 | `Octopus.Remote`（官方库） |
| host 监听、方法分派、ACP 数据结构 | `Octopus.Remote.Host`（官方库） |

本项目只实现 `IHostWorkspace`（`DeskWorkspace`），把 `DeskModel` 里的消息/审批翻译成 ACP 条目。

完整协议（管道报文形状、状态字段、远程方法与限额、已知偏差）见 `docs/desk-protocol.md`。

## 运行

```powershell
cd codebuddy-desk\CodeBuddyDesk
dotnet run
```

首次会还原 `Aprillz.MewUI.Backend.Direct2D` 与 Octopus 的两个工程。

## 只依赖 Win32 + Direct2D（裁剪 DLL）

不要引用 `Aprillz.MewUI` 元包 —— 它会把三个平台宿主（Win32 / X11 / macOS）和四个渲染后端
（Direct2D / GDI / MewVG×2）全部拉进输出目录。**只引用后端包**即可，依赖链自带平台与核心：

```
Aprillz.MewUI.Backend.Direct2D → Aprillz.MewUI.Platform.Win32 → Aprillz.MewUI.Core
```

```xml
<PackageReference Include="Aprillz.MewUI.Backend.Direct2D" Version="0.22.1" />
```

```csharp
Win32Platform.Register();
Direct2DBackend.Register();   // 必须注册后端，否则首次布局抛 No graphics backend registered
```

效果（Debug 输出目录）：

| | 元包 | 只引用 Direct2D |
| --- | --- | --- |
| MewUI 相关 DLL | 9 个（含 GDI、MewVG×3、MacOS、X11） | **3 个** |
| 全部 DLL | 17 个 | **7 个** |
| 发布包总大小（win-x64, framework-dependent） | — | **6.7 MB / 7 个 DLL** |

发布：

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

> 不要给项目设 `RuntimeIdentifier`：那会把输出目录改成 `net11.0\win-x64\`，
> 连带让「配置跟着 exe 走」的位置变化、设备身份丢失。RID 只在 `dotnet publish` 时给。

### 界面用到的 MewUI 细节（踩过的坑）

- **整体字号**在 `ThemeManager.DefaultMetrics` 上调，必须在应用启动前设：

  ```csharp
  ThemeManager.DefaultMetrics = ThemeMetrics.Default with
  {
      FontSize = 14, FontSizeSmall = 12, FontSizeMedium = 16,
      FontSizeLarge = 20, FontSizeExtraLarge = 24, BaseControlHeight = 32
  };
  ```

  `ThemeMetrics` 是 record，用 `with` 改；出厂值是 12/11/14/18/22、基线高 28，这里统一 +2 并把
  基线高加到 32 —— 只放大字号不改基线高，按钮和输入框的行高会跟不上、字被裁掉。
  字号是**控件级**属性、没有继承关系，所以还要避免个别控件写死的字号破坏层级。
- `TabControl.Tabs` 是**只读**的：加用 `AddTab(item)`，删用 `RemoveTabAt(index)`；没有 `IndexOf`；
- `TabItem.Header` 是 `Element`（不是字符串），`AddTab` 会校验它非空 —— 用 `new Label().Text(...)`；
  单独设 `HeaderText` 会在 AddTab 时抛 `TabItem.Header must be set`；
- `StackPanel` 默认纵向，工具栏/按钮行要显式 `.Orientation(Orientation.Horizontal)`；
- 消息区用 `ScrollViewer().Height(470).Content(panel)` 固定高度，能滚；
- 二维码用 `ImageSource.FromBgraPixels` + `Image().Source(...)`，按整数倍放大避免模糊。

### 自检（不开界面也能验证）

```powershell
# 数据层：连上所有实例，把实例/会话/消息数写到 probe.log
.\bin\Debug\net11.0\CodeBuddyDesk.exe --probe

# 界面层：渲染 6 秒后把标签页数量、每页会话/消息数写到 uicheck.log，然后退出
.\bin\Debug\net11.0\CodeBuddyDesk.exe --uicheck

# 带 Octopus host：自动启动 host，60 秒内可被设备连接；端口、设备 id、配对链接写到 hostcheck.log
.\bin\Debug\net11.0\CodeBuddyDesk.exe --hostcheck

# 二维码自检：生成链接与二维码，用官方 PairingLink 解析器往返校验，并把二维码画成 ASCII 写进 qrcheck.log
.\bin\Debug\net11.0\CodeBuddyDesk.exe --qrcheck

# 标识自检：缺省值、落盘、改名校验、64 字节截断（不出界面，写完 identitycheck.log 就退出）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --identitycheck

# 消息自检：dump 所有消息，看每对话是否 ≤32 条、有无 \uXXXX 转义残留
.\bin\Debug\net11.0\CodeBuddyDesk.exe --dumpcheck

# 字号自检：出厂默认 vs 实际生效的度量
.\bin\Debug\net11.0\CodeBuddyDesk.exe --fontcheck

# 审批自检：未审批的永不被 32 条上限挤掉，已审批的可删除
.\bin\Debug\net11.0\CodeBuddyDesk.exe --approvalcheck

# 日志自检：制造普通异常 / 内部异常链 / 异步异常，核对 log.txt 里是否齐全
.\bin\Debug\net11.0\CodeBuddyDesk.exe --logcheck

# 消息过滤自检：真实 ACP 样例 → 片段，确认工具参数不泄漏、无转义、行区间/diff 正确
.\bin\Debug\net11.0\CodeBuddyDesk.exe --filtercheck

# 崩溃自检：在 UI 线程抛异常，确认被拦下、写入日志、程序继续存活
.\bin\Debug\net11.0\CodeBuddyDesk.exe --crashcheck

# 自动启动自检：主机是否自动开、中继是否按「能否无人工连上」正确决策
.\bin\Debug\net11.0\CodeBuddyDesk.exe --autostartcheck

# 自动中继自检：临时写入假访问密钥，确认判定为可自动连、且不发起设备码登录（跑完自动恢复配置）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --autorelaycheck

# 重启逻辑自检：崩溃计数、熔断、窗口过期（不真的重启）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --restartcheck

# 熔断后健康重置：造一个熔断状态，稳定运行后计数应清零（用 CBD_HEALTHY_SECONDS 缩短等待）
$env:CBD_HEALTHY_SECONDS='3'; .\bin\Debug\net11.0\CodeBuddyDesk.exe --healthyreset

# 真实崩溃：真崩一次，验证自动拉起与熔断（会连续崩 4 个进程后停止，注意别在重要会话时跑）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --crashreal

# host + 中继：把登录验证码写进 relaycheck.log，等浏览器确认（最多 30 分钟）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --relaycheck

# 会话标签页自检：注入 3 个会话的假实例，确认多 tab、切换、分隔线
.\bin\Debug\net11.0\CodeBuddyDesk.exe --tabcheck

# bd 读取自检：有任务 / 空库 / 库不可达 / 没有 .beads / 目录不存在，五种都不许抛异常
.\bin\Debug\net11.0\CodeBuddyDesk.exe --bdcheck

# 自动继续逻辑自检：空闲门槛、冷却、配额、同批任务重复保护、设置往返（不发真实消息）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --autocontinuecheck

# 提问卡片自检：真实 pendingQuestion 形状解析、边界情况、答案 JSON 形状
.\bin\Debug\net11.0\CodeBuddyDesk.exe --questioncheck
```

**所有自检都可以加 `--hold`**：程序写完日志后不退出，窗口和弹窗都留着给你看。
不加 `--hold` 时写完日志就退出（脚本里用这个）。

```powershell
# 看二维码弹窗：程序不会自己关掉，看完手动关窗口
.\bin\Debug\net11.0\CodeBuddyDesk.exe --qrcheck --hold
```

> 自检里弹窗一律走非模态 `Show`：`ShowDialog` 会开嵌套模态循环，把自检的后续代码卡死
> （日志写不完、`FinishCheck` 也执行不到）。

用官方客户端栈当设备验证（另一个终端）。第二个参数可以是地址，也可以是**二维码里的整个链接**：

```powershell
# 直接连局域网地址
dotnet run --project octopus-proxy\ProxyProbe -- ws://127.0.0.1:47800 "只回复两个字：收到"

# 或者按配对链接走一遍（等价于手机扫码）
dotnet run --project octopus-proxy\ProxyProbe -- "octopus://pair?v=1&id=…&fp=…&t=…&a=ws%3A%2F%2F192.168.101.3%3A47800"
```

## 实测

| 项 | 结果 |
| --- | --- |
| 同时连多个 IDE 实例 | ✅ 2~3 个存活实例（aitools 18416 / testcode 20288） |
| 每实例一个标签页 | ✅ `tabs=2`，header 分别是 `aitools (18416)` / `testcode (20288)` |
| 每页独立会话/消息/选中 | ✅ `sessions=1 messages=32` / `sessions=1 messages=24`（都 ≤32） |
| Octopus host | ✅ 设备连上，`project/list` 返回 2 个项目（`ide:18416`、`ide:20288`） |
| ACP attach | ✅ 两个项目的对话都拿到快照（条目 32 / 24） |
| 发提示 | ✅ `acp/prompt` 落到对应 IDE 窗口 |
| 中继注册 | ✅ 打通到 `/v1/auth/device`，拿到验证码与验证地址（需人工确认一次） |
| 二维码 | ✅ `version=9 size=53`，弹窗 520×660，渲染与打开均无异常 |
| 配对链接往返 | ✅ 官方解析器读回 `id/fp=32 字节/token=16 字节/name/addresses` 全部正确 |
| 按链接配对 | ✅ ProxyProbe 用该链接连上 `ws://192.168.101.3:47800`，拿到 2 个项目 |
| 缺省标识 | ✅ `cbd-DESKTOP-272I8QA`，服务器与配对链接里 `n=` 都是它 |
| 标识自定义 | ✅ 改名后落盘、重读一致；空串回落缺省；40 个汉字截到 63 字节 |
| 消息上限 | ✅ 每对话 32 条硬上限，界面与 Octopus 端都是 32 |
| 未审批保留 | ✅ 灌 620 条消息后 messages=32、pending 仍是 1 |
| 已审批可删 | ✅ 处理后 pending=0，不残留记录 |
| 窗口与布局 | ✅ 430×880；工具栏单行（实测 355×32 在 410 宽内不换行），消息区自适应（393×425） |
| 异常日志 | ✅ 类型/消息/上下文/文件行号/堆栈/内部链/异步异常全部落盘（`--logcheck` 七项校验通过） |
| UI 异常兜底 | ✅ UI 线程抛异常被拦下并记录，程序继续刷新（`--crashcheck`：`stillAlive=True`） |
| 自动启动 | ✅ 主机自动开启（`running=True`）；无登录态时跳过中继且不弹登录框（`noSignInPrompt=True`） |
| 自动连中继 | ✅ 有访问密钥时判定 `canAutoRelay=True` 并真正发起注册，全程无验证地址；配置用后自动恢复 |
| 崩溃自动重启 | ✅ 真实崩溃连拉 3 次新进程，第 4 次熔断停止，无残留进程 |
| 正常退出不重启 | ✅ `--uicheck` 退出后无进程残留，不生成 `restart-state.json` |
| 熔断后恢复 | ✅ 造 `Crashes=3` 状态启动，稳定运行 3 秒后自动清零为 0 |
| 消息过滤 | ✅ 真实 ACP 样例 7 片段全对：思考折叠、参数不泄漏、`L565-594`、`+4 -2`、命令只留首行 |
| 真实渲染 | ✅ 从界面控件读回每行文字：`· 已读取 …L395-424`、`· 编辑 …+18 -12`、`· 深度思考` |
| 会话多 tab | ✅ `--tabcheck` 注入 3 个会话：`convTabs=3`、标题各自独立、切到第 2 个后内容随之改变 |
| 段间分隔 | ✅ 2 条消息 → `separators=1`；真实会话 32 条消息 → 31 条分隔线 |
| 自检弹窗不自动关 | ✅ `--qrcheck --hold` 10 秒后进程仍在、`[dialog]` 日志完整；不加 `--hold` 则正常退出 |
| bd 读取 | ✅ 5 种目录（有任务/空/库不可达/无 .beads/不存在）全部零异常；`seq\server` 正确读出 `P4 server-p9c` |
| 自动继续 | ✅ 11 项逻辑断言全过：空闲门槛、冷却 45s、同批 3 次即停、任务变化后恢复、用户消息未答复不催、每小时上限 |
| 自动继续默认关 | ✅ `defaultOff=True`、`persistedOn/Off` 往返正确；界面 `autoLine=自动继续：关` |
| 提问卡片 | ✅ 真实形状解析出 3 问（单选/多选/自由输入）；id 缺失补 `q-0`、非字符串 option 被丢弃；答案 `{"q1":"方案 B：加开关"}` 中文不转义 |
| 提问渲染 | ✅ 注入 3 选项提问后：tab 显示 `⚠1`，消息区出现「❓ 需要你选择」，`buttons=4` |
| 依赖裁剪 | ✅ MewUI DLL 9→3，全部 DLL 17→7；Direct2D 下界面/二维码/弹窗/发布版均正常 |
| 字号 | ✅ 出厂 12/11/14/18/22 基线高 28 → 生效 14/12/16/20/24 基线高 32；字体 `Microsoft YaHei UI` |

## 已知限制

1. **标签页内的布局仍是单列**：会话列表（限高 96）、消息、待审批、输入框垂直排列；消息区随窗口伸缩。
2. **一条连接最多 8 个对话**：IDE 侧上限；更多对话需要再开一条连接。
3. **轮询而非推送**：界面 250ms 拉快照，Octopus 侧 400ms 拉 diff，延迟可接受但不顺滑。
4. **删掉 `device-key.json` 会换设备 id**：密钥在 exe 同目录，删掉文件（或换电脑、换文件夹）就是新身份，手机端要重新配对。
5. **配对要人点「允许」**：窗口里显示六位码；`--hostcheck` / `--relaycheck` 才会自动放行（仅测试用）。
6. **文件只读**：Octopus 客户端能浏览项目目录，不能写；改动让 IDE 里的 AI 做。
7. **只留 32 条**：老消息丢弃后不再恢复（IDE 侧仍有完整记录，重新 attach 也只会再取最近 32 条）。
