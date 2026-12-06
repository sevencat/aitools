# octopus-proxy：CodeBuddy IDE ⇄ Octopus

把 CodeBuddy IDE 冒充成一台 Octopus 的「电脑」：Octopus 客户端能看到 IDE 里的对话、发提示、点通过/拒绝；
IDE 里的消息和工具调用实时推到 Octopus。协议细节见 [`../docs/octopus-host-proxy.md`](../docs/octopus-host-proxy.md)。

```
CodeBuddy IDE ──命名管道(JSON-RPC)──> ide-signal.mjs ──HTTP──> Octopus.CodeBuddyProxy ──SecureChannel──> Octopus 客户端
   (ide-acp/<pid>.json 里的令牌)         (归一化事件)          (IHostWorkspace 实现)      ↑ 中继只搬字节
```

## 关键点：不重写协议

`Octopus.CodeBuddyProxy` 直接引用 `Octopus-1.0.3026/src/Octopus.Remote` 与 `Octopus.Remote.Host`：

- 身份、SecureChannel 握手、AES-GCM 记录、6 字节帧、JSON-RPC 分派、配对、访问密码、中继注册
  **全部用 Octopus 自己的实现**；
- 代理只实现 `IHostWorkspace`（`CodeBuddyWorkspace.cs`），把 IDE 的对话/审批翻译成 ACP 消息。

所以它和 Octopus 官方客户端是真兼容，不是"看起来像"。

## 目录

| 文件 | 作用 |
| --- | --- |
| `Octopus.CodeBuddyProxy/IdeBridgeClient.cs` | 访问 `ide-signal` 控制口：状态、对话列表、转录、发消息、审批、取消 |
| `Octopus.CodeBuddyProxy/CodeBuddyWorkspace.cs` | `IHostWorkspace`：项目/会话/ACP 附件/审批/文件 |
| `Octopus.CodeBuddyProxy/Program.cs` | 起 host、开配对、可选中继登录 |
| `Octopus.CodeBuddyProxy/FileRelaySessionStore.cs` | 中继登录态落盘（刷新令牌） |
| `ProxyProbe/` | 用官方客户端栈当「设备」做端到端自测 |

## 用法

```powershell
# 1) IDE 桥接
node ide-bridge\ide-signal.mjs --cwd F:\github\testcode --port 5271

# 2) 代理（局域网）
dotnet run --project octopus-proxy\Octopus.CodeBuddyProxy -- --ide http://127.0.0.1:5271 --lan 47600

# 3) 走 Octopus 服务器（首次会打印浏览器登录地址，确认一次即可，之后自动刷新令牌）
dotnet run --project octopus-proxy\Octopus.CodeBuddyProxy -- --ide http://127.0.0.1:5271 --relay https://octoterm.si

# 4) 自测
dotnet run --project octopus-proxy\ProxyProbe -- ws://127.0.0.1:47600 "只回复四个字：代理连通"
```

参数：`--lan <port>`、`--password <八位>`、`--trust-all`（仅本机调试）、`--name`、`--state <dir>`、
`--relay <url>`。运行时目录默认 `%LOCALAPPDATA%\OctopusCodeBuddyProxy`（设备密钥、配对记录、中继会话）。

## 在 IDE 里会看到什么

代理连上后，Octopus 客户端里这台「CodeBuddy IDE」有：

- 1 个项目：IDE 打开的工作区（`f:\github\testcode`）；
- 每个 IDE 对话是一个 GUI 会话；
- 打开会话能看到真实历史消息，之后逐条实时增长；
- 发提示 = 在 IDE 里发提示；
- 有权限确认时出现审批卡片，「通过/拒绝」直接落到 IDE。

## 现状

已验证：配对、`host/info`、`project/list`、`item/list`、`agent/catalog`、`acp/attach`、`acp/prompt`、
`acp/update` 实时推送（详见 docs 的实测表）。

未验证：`acp/respond` 的真实点击（该 IDE 实例关闭了安全确认）、中继登录（需浏览器确认一次）。

限制：一次只跟一个对话；600ms 轮询；不建/不删/不改对话标题；终端、Git、Bot、SSH 明确拒绝。
