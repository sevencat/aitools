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

## 空闲时自动继续（bds ready 有任务就催一句）

**默认关闭**，在「更多」里打开（`settings.json` 的 `autoContinue`）。

打开后每 5 秒评估一次：某个实例的当前会话空闲了、而它工作目录里的 `bds ready` 还有任务，
就替用户发一句「继续 …」。发送走的就是「发送」按钮那条 `prompt/submit`，没有第二条通道。

**命令是 `bds`**（BeadSharp，`bd 1.3 compatible`），不再调用旧的 `bd`，也不做回退 —— 本机 PATH 里
只有 `bds`。

**前提**：实例的工作目录下必须有 `.bdsharp`（`bds init` 生成）。`bds` 是**按工作区**的 —— 同一个命令
在不同 cwd 看到的是完全不同的库，所以驱动只能对着 `instance.Cwd` 跑，不能对着 Desk 自己的目录跑。
顺带一个好处：`bds` 会往父目录找 `.bdsharp`，所以实例停在子目录里也能读到上层工作区的任务。

判定条件（全部满足才发）：

| 条件 | 说明 |
| --- | --- |
| 没有 inflight | `hasInflight == false` |
| 没有待审批 | 有审批时发指令只会被卡住 |
| 最后一条不是用户消息 | 否则说明上一句还没被回答，再发只会堆积 |
| 连续空闲 ≥ 20 秒 | 避开两次回复之间的间隙 |
| `bds ready` 非空 | 且能解析出 `{"issues":[…]}` |

四道保护（自动驱动编码 agent 是会烧 token、也可能改错文件的，这些不是可选）：

| 保护 | 行为 |
| --- | --- |
| 冷却 | 两次催促至少间隔 45 秒 |
| 每小时上限 | 最多 10 次，到点停止 |
| 同批任务重复保护 | 同一批 ready 任务催 3 次、agent 仍回到空闲且任务没变 → 停止，等 `bds ready` 变化 |
| 重入保护 | 上一轮还没返回（发指令最长 15 秒）时不再进入，避免重复发送 |

读 `bds` 的几个现实坑（都在 `BeadsReady` 里处理了）：

- **输出是对象不是数组**：`bds ready --json` 给 `{"issues":[…]}`，而老 `bd` 是裸数组 —— 两种都解析，
  否则换 CLI 之后自动继续会静默失效（一条都读不出来，界面还一片安静）；
- 工作区没初始化时 **stdout 为空、原因只在 stderr**（`not a BeadSharp workspace … run 'bds init'`），
  把这行带到界面（「bds：…」），不要当成「没有任务」；
- 退出码非 0 且结果为空时，同样把 stderr 的原因带出来；
- 命令 10 秒超时并杀进程树，避免把界面刷新拖死；
- 结果缓存 12 秒，不会每 5 秒起一个进程；
- 解析失败 / 目录不存在 / PATH 里没有 `bds` → 一律返回空并记原因，**绝不因为读不出来就去催 agent**。

一个反直觉的实现细节：agent 从空闲变成工作中时**不能**清零「同批已催次数」。否则
「催一次 → 干一下 → 又空闲 → 再催」会永远循环，重复保护形同不存在。只有 `bds ready` 的内容变了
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

工具摘要的映射规则（`MessageParts.DescribeTool`）分三层，缺一层就会显示歪：

**第 1 层：按工具名认**（名字做归一化：只留字母并转小写，所以 `Read` / `read_file` /
`mcp__filesystem__read_file` 都能落到同一个分支）

| 工具 | 显示 |
| --- | --- |
| `Read` | `已读取 …\RelayClient.cs  L565-594`（offset+limit 换算成行区间） |
| `Edit` | `编辑 …\DeskWindow.cs  +34 -3`（新增/删除行数） |
| `Write` | `写入 …\Xxx.cs  +71` |
| `Grep` / `Glob` | `搜索 <pattern>  (路径)` / `查找 …` |
| `PowerShell` / `Bash` | `运行 <第一行命令>` |
| `WebSearch` / `WebFetch` | `搜索网络 <query>` / `抓取 <url>` |
| `ViewImage` | `查看图片 <路径>` |
| `Browser*` | `查看页面` / `点击元素` / `输入文本` / 读取控制台 / 查看网络 … |

**第 2 层：名字认不出时按参数形状推断** —— 同时有 `old_string`/`new_string` 就是编辑；
有 `file_path` + `content` 是写入；有 `pattern` 是搜索；有 `command` 是运行；只有路径就是读取。
文件类工具的参数形状辨识度很高，比依赖 `name` 可靠。

**第 3 层：最后的兜底** —— 剔掉「开始时间：…」这类纯 UI 文案后才用 `title` / `name`。

> 这一层是踩坑补的：早期实现直接 `name ?? title ?? "tool"`，而 `title` 常常是 UI 文案
> （截图里那个黑框的「开始时间: 2026/12/06 GMT +08:00 08:41:53」），于是本该显示
> 「编辑 xxx +3 -4」的行被整段文案替换掉了。`--filtercheck` 里 `noUiTitleLeak` 就是防它回退。

另外几条防噪规则：

- 路径超过 46 字符压成「开头…文件名」，文件名始终保留；
- 命令先剥掉 `[Console]::OutputEncoding=…;` 这类编码样板，否则截断后只剩样板、真正的命令看不见；
- 连续重复的同一行只留一条（`深度思考`、`TaskCreate` 常连着来好几遍）；
- 没有任何片段、也不在输出的消息整条跳过，不会在屏幕上留一个空标题。

摘要强制单行（内部换行压成空格），避免一条工具调用把整个列表撑乱。
`--filtercheck` 用真实 ACP 样例验证：参数不泄漏、无 `\uXXXX`、无 JSON 花括号、行区间与 diff 都正确、
UI 文案不泄漏、`mcp__` 前缀能认。

## 消息抓包日志（messages.log）

显示歪了要能查。每条从 IDE 收到的消息都落到 **exe 同目录的 `messages.log`**，
一行一条 JSON，用 NLog 写（`MessageLog.cs`）：

```json
{"pid":14160,"conversationId":"…","messageId":"…","role":"assistant","streaming":false,
 "parts":[{"kind":"tool","text":"已读取 …DeskWorkspace.cs  L400-454"}],
 "raw":"[{\"type\":\"tool-call\",\"tool\":{\"name\":\"Read\",…}}]"}
```

关键设计：

- **`parts` 和 `raw` 一起记**：一份是界面实际显示的内容，一份是协议原始字段。
  「显示成那样」到底是解析错还是渲染错，对照一眼就分得清；
- **按内容去重**：流式输出时同一条消息会被推几十次，不去重会把日志刷满
  （实测未去重 66 条消息写了 594 行，去重后 66 行）；
- **`raw` 截断到 8000 字符**：工具参数里常带整段文件内容，不截会迅速吃磁盘；
- **按天归档、保留 7 份**（`FileArchivePeriod.Day` + `ArchiveSuffixFormat = ".{0:yyyyMMdd}"`）；
- **写失败绝不影响主程序**：初始化失败就整体停用，不让日志把消息处理拖垮。

> NLog 6 的归档 API 变了：`ArchiveNumbering` / `ArchiveFileName` 已废弃，
> 改用 `ArchiveSuffixFormat`；`ConcurrentWrites` 也已被移除。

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

> 每个实例页顶部那行「● 已连接 · cwd · N 个对话」已经去掉：它占一行高度，信息却几乎不变。
> 断线改为在实例 tab 标题上显示「未连接」，异常在会话里用红条显示（见「报错与重试状态」）。

### 每 3 秒扫描一次（自动发现新开的 IDE）

实例目录是 **`%USERPROFILE%\.codebuddy\ide-acp\<pid>.json`**（里面是命名管道名与本次运行的令牌）。
程序每 3 秒扫一次：新出现的 IDE 自动接上，退出的自动清掉，不用手动点「刷新」。

难点不是发现新增，而是**别把好连接误杀**。IDE 会时不时重写 `<pid>.json`（令牌刷新），
扫描时正好读到半个文件就会解析失败 —— 如果把这当成「实例消失」，一条正常连接会被反复断掉重连。
所以 `InstanceSync.Plan` 分三种情况：

| 情况 | 处理 |
| --- | --- |
| 进程已退出 | 移除，**连模型里的标签一起清掉**（否则留个永远「未连接」的空页） |
| 进程还活着，但这次没扫到 | **保持不动** —— 多半是文件正在被重写 |
| 进程还活着，端点（管道名或令牌）变了 | 重连 —— 旧令牌已失效，不换会一直连不上 |

另外两个必要的细节：

- **接入时立刻登记到模型**，不等首次连接结果。否则标签要等 5 秒连接超时才出现，连不上就永远不出现，
  用户会觉得「明明开了新 IDE，这里什么都没发生」；
- **只做增量**：完全一致的实例每轮都会被跳过（`Plan` 返回空），所以 3 秒这个频率不会重复 attach、
  也不会打扰 IDE。手动「刷新」才走全量重连（`forceReconnect: true`）。

`--scancheck` 覆盖 9 种情形：空、新增、完全一致（必须安静）、进程退出、文件正在重写（必须保持不动）、
令牌轮换、管道名变化、混合、强制刷新。

### 会话也要定期拉（运行中新开的会话）

`conversation/list` **只在建连时调一次**的话，运行中新开的会话永远不会出现 —— IDE 不会主动把它推过来。
所以连接存活期间每 5 秒重拉一次（`WatchConversationsAsync`），与读循环并发跑，读循环结束就一起停。

三个必须守住的点：

| 问题 | 处理 |
| --- | --- |
| 每轮都重新 attach 会重灌历史消息 | 已订阅的会话跳过（`ConversationSync.Plan`），实测 22 秒内每个会话只 attach 一次 |
| IDE 一条连接最多 8 个订阅 | 到上限就放弃新会话并记一行，**绝不为订阅新的去断开用户正在看的会话** |
| 会话多于 20 个时 `list` 只返回最近的 | 只有「返回数量 < limit」才判断删除；正好等于 limit 说明可能被截断，**一律不删** |

#### 关掉的会话也要同步（删除）

之前只增不删，于是 IDE 里关掉会话后，这边会永久留一个点不开的空会话页。现在补上删除，
但**删除比新增危险得多**，所以判据很保守：

```
listed.Count < limit  →  列表是完整的  →  不在返回里的已订阅会话 = 被关掉了 → 删除
listed.Count >= limit →  列表可能被截断 →  一律不删（否则误删界面上还看得见的旧会话）
```

删除时同时做三件事（少一件都会留下残迹）：

1. `_subscribed.Remove(id)` —— 否则以后同名 id 出现时会被当成已订阅而跳过；
2. `_model.RemoveConversation(...)` —— 模型里不删，界面就还会渲染它；
3. 发 `conversation/detach` —— 不退订的话 IDE 那条管道的 8 个订阅名额一直被占着。

另外：`conversations.Count == 0` 时**不能提前 return**。关掉最后一个会话时列表正好是空的，
提前返回就永远同步不到「全关」。

诊断日志只在会话数量变化时记一行（`conv-refresh · 会话数 1 -> 2`），
所以「定期拉取在跑」不能只靠日志证明 —— `IdeConnection.ConversationRefreshCount` 是自检用的计数器，
`--convwatchcheck` 用它确认 13 秒内确实刷新了 3 次。

`--convcheck` 覆盖 12 种情形：空、首次全订、全部已订（必须安静）、新会话、已达上限、差一个满、
服务端重复项、**单个关闭**、**全部关闭**、**列表正好等于 limit（必须不删）**、**关闭同时新开**。
`--tabcheck` 再验证界面那一半：模型里删掉一个会话后，会话 tab 立刻从 `convTabs=3` 变成 2。

## 报错与「重试」状态（以前完全看不到）

IDE 因**上下文超限**、请求失败或被打断而停下来等用户点「重试」时，Desk 之前什么都不显示 ——
界面看起来只是「对话突然不动了」。原因有两层，都是漏解析：

| 位置 | 以前 | 现在 |
| --- | --- | --- |
| `state.error` | 完全没解析 | `ParseError` 支持字符串与对象两种形态 |
| 报错消息 | `messageType:"system"`、正文为空 → 被当空消息跳过 | 正文空但有 `error` 时转成 `KindError` 片段 |

`state.error` 有两种形态（都实测过）：纯字符串，或对象
`{ code, message, requestId, traceId, data }`（IDE 内部 `Iti()` 造的就是后者，`code` 常见 3012）。
没有 `message` 时退回 `data` 序列化 —— 总比什么都不显示强。

界面三处提示：

- **会话 tab 标题**加「出错」标记，扫一眼就知道哪个会话要处理；
- **会话顶部红条**（在滚动区外，不干扰消息区按行号对齐的增量渲染）写明原因，并按文案粗判是不是
  上下文超限：是则提示「先在 IDE 里压缩上下文或新开会话，再重试」，否则提示「点重试」；
- 消息流里那条报错本身渲染成浅红卡片（`KindError`），不会和正常回复混在一起。

状态恢复正常后红条会自动收起（`Failed` 为假即隐藏），不会一直误报。
`--errorcheck` 覆盖解析（null / 字符串 / 对象带 code / 无 message 走 data 兜底 / 空正文转 error 片段），
`--tabcheck` 覆盖界面（注入「上下文超限」→ `visible=True` 且标题带「出错」，清除后 `visible=False`）。

## 审批卡片要显示「到底要做什么」

以前审批卡片只有一行「⚠ 需要审批：PowerShell」，用户根本没法判断该不该放行 ——
PowerShell 要跑什么？WebFetch 要访问哪个网址？全看不到。

**根因是协议就这样**：IDE 的 `pendingPermissions` 只下发

```
{ requestId, title, options: [{ id, label, kind }] }
```

`title` 就是工具显示名（IDE 侧 `zns()` 里 `title: t.displayName`，**不是**工具参数）。

**办法是按 id 反查**：`requestId` 就是工具调用的 `toolCallId`（IDE 侧 `requestId: t.toolCallId`），
所以从消息流的 `tool-call` 里按 `tool.id` 找到那次调用，把参数取出来。

```
state.pendingPermissions[].requestId  ==  content[].tool.id
```

实现分三层：

| 层 | 做什么 |
| --- | --- |
| `MessageParts.ExtractToolDetails` | 从 content 收集 `tool.id → 「工具名 + 完整参数」` |
| `DeskModel.ConversationState.ToolDetails` | 按会话存起来（只在审批时需要，不挂在每个片段上） |
| `DeskModel.Snapshot` | 给每个 `ApprovalSnapshot` 补 `Detail`，查不到则为 null |

**详情与聊天流摘要的区别**（`DescribeToolRequest` vs `DescribeTool`）——这点很关键：

| | 聊天流摘要 | 审批详情 |
| --- | --- | --- |
| 长度 | 截断 120 字符 | 命令/脚本 2000、路径 500 |
| 行数 | 只取第一行 | 多行保留 |
| 编码样板 | 剥掉 | 也剥掉（那是 Desk 注入的，不是用户要审的） |
| 路径 | 压成「开头…文件名」 | 完整保留（审批要看准路径） |

界面：命令放在带浅灰底和边框的方框里、**等宽字体**（`DeskTheme.MonoFont`），
超过 1200 字符截断。等宽是刻意的 —— 审批时看错一个字符代价太大。

某个工具的参数没命中已知字段时，把 `args` 原样贴出来（限 800 字符），总比只显示工具名有用。
关联不到时优雅退化成只有标题。

`--approvalcheck` 覆盖三类（命令 / 网址 / `mcp__` 前缀）+ 关联不到的情况；
`--tabcheck` 与 `--approvalshot` 验证界面（`approval-shot.png`）。

### 关联是否命中，看日志

`permission` 这一行只在待审批集合变化时记一次：

```
permission · conv=… 待审批=1 可关联的工具调用=32 requestIds=call_00_…
```

若 `requestIds` 里的 id 和日志里工具调用的 id 形态不同，就说明这个假设不成立，得换关联方式。

## 自动滚到底部（启动时 + 来新消息时）

聊天界面默认行为：打开就在最新一条，来新消息跟着往下走。但**用户往上翻时不能打断**——
否则想回看上文，每 250ms 一轮刷新就把他拽回底部。

`ConversationView.WantBottom` 表示「是否跟随」，默认 true。判定规则：

| 事件 | 处理 |
| --- | --- |
| 打开 / 首次渲染 | `Rows.Count == 0` → 直接贴底 |
| 内容变长（`OffsetDelta≈0` 且 `ExtentDelta>0`） | **不改意愿**，只按现有意愿贴底 |
| 用户滚动（`OffsetDelta≠0`） | `WantBottom = IsAtBottom()` —— 到底部就恢复跟随，离开就暂停 |

中间那条是关键。流式输出的特征正是「offset 不动、extent 变大」，
若把它当成「用户离开了底部」，跟随会在一句话说完之前就停掉 —— 这是这类功能最常见的坑。

两个实现上的坑：

- **不能靠 `Dispatcher.Post` 猜时机**。内容刚加进视觉树时 `Extent` 还是旧值，
  立刻设 offset 会停在「上一屏的底部」，实测差整整一屏（`max=1885` 时停在 `1785`）。
  正确做法是订阅 `ScrollViewer.ScrollChanged`，等 `Extent` 真的变了再滚；
- **代码自己设 offset 也会触发 `ScrollChanged`**，必须用 `ApplyingScroll` 标记排除，
  否则一次贴底会被当成「用户滚到了底部」。

重建前先采样 `IsAtBottom`（重建会改 extent，之后再看就永远不在底部），
并且只有内容形状真的变了（行数 + 末行签名 + 审批/提问数）才考虑滚动，
避免每轮定时刷新都动一次滚动位置。

`--scrollcheck` 覆盖四种情形：打开时贴底、来新消息跟随、**用户上翻后不被打断**、滚回底部后恢复跟随。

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

## 界面：Avalonia + Fluent 2

> 这一节原先是 MewUI 的内容，项目已迁到 Avalonia，这里同步更新。

依赖只有三块（`CodeBuddyDesk.csproj`）：

```xml
<PackageReference Include="Avalonia" Version="12.2.0" />
<PackageReference Include="Sevencat.Avalonia.Win64Aio" Version="12.2.0.1" />   <!-- 托管+原生合并的 win-x64 运行时 -->
<PackageReference Include="MarkView.Avalonia" Version="12.2.0" />             <!-- 消息正文的 Markdown 渲染 -->
<PackageReference Include="NLog" Version="6.2.2" />                            <!-- 消息抓包日志 -->
```

`Avalonia` 与 `Win64Aio` 的版本必须对齐（12.2.x）：`Win64Aio` 只提供 Win32/Skia 的原生与托管胶水，
不含 Avalonia 本体，版本错位会在启动时因托管/原生不匹配直接挂掉。

启动链在 `DeskApp.BuildAvaloniaApp`：显式 Win32 + Skia + HarfBuzz + Inter，
渲染走 `Win32RenderingMode.AngleEgl`。

### Fluent 2 主题

```csharp
Styles.Add(new Fluent2Theme());   // DeskApp.Initialize
```

**颜色一律取主题令牌，不写死色值**（`DeskTheme` 里集中转发）：

| 用途 | 资源键 |
| --- | --- |
| 次要文字（时间、说明） | `TextFillColorSecondaryBrush` |
| 卡片底 | `CardBackgroundFillColorDefaultBrush` |
| 卡片描边 | `CardStrokeColorDefaultBrush` |
| 强调色（选中标签/待处理） | `AccentFillColorDefaultBrush` |
| 次级填充（输入框、次要按钮） | `SubtleFillColorSecondaryBrush` |
| 窗口底 | `ApplicationPageBackgroundThemeBrush` |

两个踩过的坑：

- **窗口底不能用 `LayerFillColorDefaultBrush`**：它是半透明的 `#80FFFFFF`，而 Win32 后端默认不开 Mica，
  半透明直接叠在黑色上，整个窗口发灰。`ApplicationPageBackgroundThemeBrush` 才是不透明的页面底色。
  `--themecheck` 会把每个令牌的实际值打出来，一看就知道有没有落回兜底色。
- **不要嵌套圆角描边**：消息本身是圆角卡片，外层会话区再套一圈圆角边框，交界处两层圆角叠在一起很脏。
  外层只留一条 1px 分隔线，靠间距分组。

`TabItem` 用 class 分两层（`instance` / `conversation`），颜色取 `DeskTheme.Accent` / `TextSecondary`，
这样跟随系统强调色与浅/深色主题。

### 界面细节（Avalonia 踩过的坑）

- **字号**：`Window.FontSize = 14`（`DeskTheme.FontSize`）做全局基线，个别控件再显式调；
- `StackPanel` 默认纵向，工具栏/按钮行要显式 `.Horizontal()`；
- `TextBlock` 默认**不折行**，长段落必须 `TextWrapping.Wrap`，否则整行被右边缘裁掉；
- 消息区滚动必须 `HorizontalScrollBarVisibility = Disabled`：否则 `ScrollViewer` 按无限宽测量，
  不折行的文本会一直延伸到窗口外；
- 工具栏用 `WrapPanel` + 短标签（「启动」「停止」「扫码」）：窄窗口下长标签（「停止 Octopus」
  「手机扫码配对」）会把整行挤成两行；
- 状态区不能用 `DockPanel` 的 `Top`：它按无限宽度测量子元素，`WrapPanel` 会以为放得下一行，
  排布时再换行就被裁掉 —— 用 `Grid` 的 `Auto` 行给有限宽度；
- `ScrollViewer` 里的内容要能被自检读回文字，遍历控件时必须穿过 `Decorator`（卡片是 `Border`），
  否则 `CollectRows` 读到空列表（曾经因此显示 `rows=0`）。

### 标签条：Material 风格（整条底色 + 白色下划线）

两层用同一套样子、只换底色，色相拉开以便一眼区分层级：

| 层 | 底色 | 字号 | 指示条 |
| --- | --- | --- | --- |
| 实例（外层） | Material Blue 700 `#0F6CBD` | 14 | 白色 3px |
| 会话（内层） | Material Teal 700 `#0F766E` | 12 | 白色 3px |

Fluent 2 的 `TabItem` 模板里**没有「底部指示条」这个部件**，靠 Style 的属性 setter 做不出来，
所以用自定义模板（`DelegateControlTemplate` + `BuildTabChrome`）。这里也有一个版本坑：
Avalonia 自带的模板工厂类在不同版本里名字不一样，自己实现 `IControlTemplate` 只依赖这个稳定接口：

```csharp
internal sealed class DelegateControlTemplate : IControlTemplate
{
    public TemplateResult<Control> Build(TemplatedControl control) => new(build(control), new NameScope());
}
```

模板只在创建时构建一次，所以选中态要自己跟：订阅 `TabItem.IsSelectedProperty` 手动切换指示条的
`IsVisible` 与文字颜色（`TabItem` 的 `Header` 变化也要跟，否则会话标题更新后仍显示旧文字）。

三个必须踩过才知道的点：

- **tab 自身要透明**，底色由各自的 `TabControl.Background` 提供，否则每个 tab 各画一块色，中间有缝；
- **每个内容区都必须自带不透明底**（实例页 `body.Background`、会话页 `scroll.Background`）。
  `TabControl.Background` 影响的是整个控件区域，内容区透明的话底色会整片透上来 ——
  实例层和会话层各踩过一次，症状都是整个消息区变成一大片蓝/青。
- 指示条放在 Grid 的第二行而不是叠在文字上，这样选中/未选中切换时文字不会上下跳。

发布：

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

> 不要给项目设 `RuntimeIdentifier`：那会把输出目录改成 `net11.0\win-x64\`，
> 连带让「配置跟着 exe 走」的位置变化、设备身份丢失。RID 只在 `dotnet publish` 时给。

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

# bds 读取自检：临时建一个工作区（有任务 / 空库）+ 未初始化 / 目录不存在，四种都不许抛异常
.\bin\Debug\net11.0\CodeBuddyDesk.exe --bdscheck

# 自动继续逻辑自检：空闲门槛、冷却、配额、同批任务重复保护、设置往返（不发真实消息）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --autocontinuecheck

# 提问卡片自检：真实 pendingQuestion 形状解析、边界情况、答案 JSON 形状
.\bin\Debug\net11.0\CodeBuddyDesk.exe --questioncheck

# 主题自检：Fluent 2 令牌是否真取到（不是兜底色），并离屏渲染一张 ui-shot.png
.\bin\Debug\net11.0\CodeBuddyDesk.exe --themecheck

# 实例扫描自检：真实目录 + 增量同步决策（别误杀好连接）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --scancheck

# 会话订阅自检：新会话检测、关闭同步（含 limit 截断保护）、订阅上限
.\bin\Debug\net11.0\CodeBuddyDesk.exe --convcheck

# 会话刷新循环自检：13 秒后 refreshCount 应 ≥ 3，证明定期拉取真的在跑
.\bin\Debug\net11.0\CodeBuddyDesk.exe --convwatchcheck

# 报错/重试状态自检：state.error 的两种形态、空正文报错消息的转换
.\bin\Debug\net11.0\CodeBuddyDesk.exe --errorcheck

# 审批详情自检：requestId 反查工具参数的三种情形 + 关联不到时的退化
.\bin\Debug\net11.0\CodeBuddyDesk.exe --approvalcheck

# 审批卡片截图：渲染到 approval-shot.png，肉眼核对等宽与换行
.\bin\Debug\net11.0\CodeBuddyDesk.exe --approvalshot

# 自动滚动自检：启动贴底、新消息跟随、用户上翻不被打断、回到底部恢复跟随
.\bin\Debug\net11.0\CodeBuddyDesk.exe --scrollcheck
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
| bds 读取 | ✅ `--bdscheck` 四种场景零异常：临时工作区读出 2 条（含优先级排序）、空工作区 0 条无错、未初始化带 `not a BeadSharp workspace`、目录不存在 |
| 自动继续 | ✅ 11 项逻辑断言全过：空闲门槛、冷却 45s、同批 3 次即停、任务变化后恢复、用户消息未答复不催、每小时上限 |
| 自动继续默认关 | ✅ `defaultOff=True`、`persistedOn/Off` 往返正确；界面 `autoLine=自动继续：关` |
| 提问卡片 | ✅ 真实形状解析出 3 问（单选/多选/自由输入）；id 缺失补 `q-0`、非字符串 option 被丢弃；答案 `{"q1":"方案 B：加开关"}` 中文不转义 |
| 提问渲染 | ✅ 注入 3 选项提问后：tab 显示 `⚠1`，消息区出现「❓ 需要你选择」，`buttons=4` |
| 工具摘要不串 | ✅ `--filtercheck` 新增回归：`title` 为「开始时间：…」时仍正确显示「已读取 …L400-454」「编辑 …+1 -3」，`noUiTitleLeak=True` |
| 抓包日志 | ✅ `messages.log` 一行一条（`pid/parts/raw`），按内容去重后 66 条消息 66 行 |
| Fluent 2 主题 | ✅ 6 个令牌全部 `found=True`；窗口底 `#FFF3F3F3` 不透明（避开 `#80FFFFFF` 的半透明发灰） |
| 主题观感 | ✅ 离屏渲染核对：工具栏一行、消息卡片有层次、无双层边框、输入框有提示语 |
| 自动扫描实例 | ✅ 程序运行中新建实例文件 → 3 秒内出现标签（`instances=2`、`tab[32100] scanprobe`）；运行 9 秒只有 2 条 scan 日志，无抖动 |
| 清理死实例 | ✅ 进程退出的旧实例不再留空标签（`instances` 从 2 降到 1） |
| 同步决策 | ✅ `--scancheck` 9 种情形全过：完全一致时返回空计划（不会每 3 秒重连）、文件半写时保持不动、令牌轮换时重连 |
| 会话自动发现 | ✅ 之前漏掉的第二个会话（`title=测试`）现在被订阅：`convTabs` 从 1 变 2 |
| 会话关闭同步 | ✅ `--convcheck` 12 项全过（含「列表正好等于 limit 时必须不删」）；`--tabcheck` 里删掉会话后 `convTabs=3 → 2` |
| 不重复订阅 | ✅ 22 秒内每个会话只 attach 一次；`--convcheck` 7 种情形全过 |
| 刷新循环存活 | ✅ `--convwatchcheck`：13 秒内 `refreshCount=3`、`loopAlive=True` |
| Material 标签条 | ✅ 离屏渲染核对：实例层蓝条 + 会话层 teal 条，选中项都是白色下划线，两处内容区都未被底色渗透 |
| 状态行已去掉 | ✅ 截图核对：蓝条下直接是青条，中间那行「已连接 · 路径 · N 个对话」不再占位；断线改在 tab 标题上显示「未连接」 |
| 报错/重试可见 | ✅ `--errorcheck` 5 项全过；`--tabcheck`：注入上下文超限 → `visible=True` + 标题「出错」，清除后 `visible=False` |
| 审批显示具体内容 | ✅ 命令 / 网址 / `mcp__` 前缀三类都反查成功；注入 `Get-ChildItem …` 后卡片显示完整命令（`approval-shot.png` 已核对等宽与换行）；关联不到时优雅退化 |
| 自动滚到底部 | ✅ `--scrollcheck` 4 项全过；真实数据启动后截图确认落在最新处（消息区底部紧邻输入框） |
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
