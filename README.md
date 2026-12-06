# CB Remote Desk

远程实时看 AI 改代码、看终端输出，并在网页上点"通过 / 拒绝"。

基于 **CodeBuddy Hooks 双向拦截**：Hook 脚本在本地把工具调用上报到服务器并**阻塞等待**远程决定，服务器把决定（`allow` / `deny` / `ask`）写回 Hook，由 CodeBuddy 执行。

> 另有两个独立项目：
> - `octopus-bridge/`：按 Octopus（本仓库 `Octopus-1.0.3026/`）的信号协议把 CodeBuddy 事件送出去，用于接入它的生态与远程。见 [`octopus-bridge/README.md`](octopus-bridge/README.md)。
> - `ide-bridge/` + `octopus-proxy/`：直接对接 CodeBuddy IDE 的本地 bridge，并作为 Octopus 的 host 把对话/审批接进 Octopus 客户端。见 [`octopus-proxy/README.md`](octopus-proxy/README.md)、[`docs/octopus-host-proxy.md`](docs/octopus-host-proxy.md)。
> - `codebuddy-desk/`：**最终形态**——一个 MewUI 窗口程序，同时管多个 IDE 实例，并内嵌 Octopus host。见 [`codebuddy-desk/README.md`](codebuddy-desk/README.md)。
>
> 三者可同时使用，互不干扰。

```
┌─────────────┐   stdin(JSON)   ┌──────────────┐   HTTP    ┌───────────────┐   SSE   ┌──────────┐
│ CodeBuddy   │ ───────────────>│ cb-hook.mjs  │ ─────────>│ C# 服务端      │ ───────>│ 网页看板  │
│ 工具调用     │ <───────────────│ 上报 + 阻塞   │ <─────────│ 事件/审批/差异  │ <───────│ 审批/意见 │
└─────────────┘  stdout(决策)    └──────────────┘  decision └───────────────┘  HTTP   └──────────┘
```

## 组成

| 部分 | 位置 | 说明 |
| --- | --- | --- |
| CodeBuddy Hooks | `hooks/cb-hook.mjs`、`hooks/settings.example.json`、`hooks/install.ps1` | 一个 Node 脚本处理全部 hook 事件，零依赖（只用 `fetch`） |
| 服务端 | `server/CbRemote.Server` | ASP.NET Core（net10.0），无第三方包：事件流、diff、审批队列、SSE |
| 网页看板 | `server/CbRemote.Server/wwwroot` | 原生 HTML/CSS/JS，无构建步骤：时间线、diff、ANSI 终端、审批卡片、远程意见 |

## 快速开始

### 1. 启动服务端

```powershell
dotnet run --project server/CbRemote.Server
```

启动横幅会打印面板地址、令牌与数据目录，例如：

```
  面板地址   http://localhost:5170/?token=96df...
  访问令牌   96df...
  审批模式   risky
  数据目录   C:\Users\<你>\.cb-remote\data
```

默认监听 `0.0.0.0:5170`，同局域网手机/另一台电脑用 `http://<本机IP>:5170/?token=...` 即可远程查看。

数据和令牌默认放在 **`~/.cb-remote/data`**，所以 `dotnet run`、直接跑 `bin/.../CbRemote.Server.exe`、发布后跑 exe 都共用同一份令牌，不会因为启动目录不同而换出一串新的。

### 2. 给目标项目装 Hook

首次使用先让服务端生成令牌（`~/.cb-remote/data/token.txt`），然后：

```powershell
# 给当前仓库装（自动读取 ~/.cb-remote/data/token.txt 或 ~/.cb-remote/token）
.\hooks\install.ps1 -Target .

# 给别的项目装，并显式指定令牌文件
.\hooks\install.ps1 -Target F:\code\my-project -ServerUrl http://192.168.1.20:5170 -TokenFile "$env:USERPROFILE\.cb-remote\data\token.txt"

# 卸载
.\hooks\install.ps1 -Target . -Remove
```

脚本会：
- 备份并合并 `<目标>/.codebuddy/settings.json`（保留你已有的 hook，重复执行不会叠加）；
- 写入 `<目标>/.cb-remote/url` 与 `.cb-remote/token`，hook 运行时会读这两个文件；
- 也可以用环境变量代替：`CB_REMOTE_URL`、`CB_REMOTE_TOKEN`。

**装完重启 CodeBuddy 会话**（Hooks 在会话启动时加载）。

> 本仓库自己装了 Hook，所以 **AI 修改 `.codebuddy/settings.json` 也会被自己拦截**（`.codebuddy/` 属于敏感路径）。这种"自举"场景下，要么先在网页上点通过，要么临时把模式切到 `off`、或先停掉服务端（Hook 探测不到服务端会直接放行），改完再恢复。日志/`systemMessage` 里会写明正在等待哪个审批。

### 3. 打开看板

浏览器打开横幅里的地址（带 `?token=`），令牌会存进 localStorage。之后打开 `http://<host>:5170/` 即可。

## 看板能做什么

- **活动时间线**：会话开始、用户消息、写入前预览、写入后实际改动、命令与输出、审批、远程意见注入。
- **变更 / 内容**：unified diff（带行号、增删底色）；写入前是*预览*，写入后是*真实*改动（服务端在 PreToolUse 保存快照，PostToolUse 对比）。
- **终端输出**：保留 ANSI 颜色（红绿黄、加粗、下划线），退出码置顶。
- **审批卡片**：风险标签、触发原因、命令或 diff 预览、倒计时；填拒绝理由后点通过/拒绝，理由会作为 `permissionDecisionReason` 回传给模型。
- **远程意见**：不拦截也能干预——AI 下一次结束回复（`Stop`）或用户下一条消息（`UserPromptSubmit`）时注入回会话。
- **审批模式**：右上角随时切换，重启后保留。
- **Git 变更**：直接拉工作区未提交的 `git diff`。

## 审批模式

| 模式 | 拦截范围 |
| --- | --- |
| `off` | 不拦截，只看 |
| `risky`（默认） | 危险命令 + 敏感路径写入 |
| `writes` | 所有写入 + 危险命令 |
| `all` | 所有写入 + 所有命令 |

"危险命令"包含：`rm -rf`、`del /s`、`Remove-Item -Recurse`、`git push`（`--force` 单独标注）、`git reset --hard`、`git clean -fd`、`npm publish`、`curl ... | sh`、关机/磁盘/注册表/服务操作、`docker rm` 等。

"敏感写入"包含：工作区之外、`.git/`、`.codebuddy/`、`.ssh/`、`.env*`、`*.pem/.key/.pfx`、`id_rsa*`、含 `credential`/`secret` 的文件名。

不上报也不拦截 `Read` / `Grep` / `Glob` 这类只读工具（避免把整段源码回传给服务端）。

## 超时与失败策略

- 审批等待 **150 秒**（`Remote:ApprovalWaitSeconds`，hook 侧 `CB_REMOTE_APPROVAL_TIMEOUT_MS`）。
- 超时没等到决定 → 返回 `ask`，**回退到本地 IDE 确认**，不会把操作静默放行。
- 服务端没启动 / 令牌错误 / 网络异常 / hook 脚本异常 → **一律放行**，绝不拖住 IDE。
- `Stop` 注入意见时带 `stop_hook_active` 防死循环。

## 配置

`server/CbRemote.Server/appsettings.json`：

```json
{
  "Urls": "http://0.0.0.0:5170",
  "Remote": {
    "DataDir": "~/.cb-remote/data",
    "Mode": "risky",
    "ApprovalWaitSeconds": 150,
    "Token": "",
    "TokenFile": "~/.cb-remote/token",
    "MaxEventsPerSession": 2000,
    "SnapshotMaxBytes": 1500000,
    "MaxDiffChars": 200000
  }
}
```

- `DataDir` 支持 `~` 展开；相对路径按内容根目录解析（不建议，启动目录一变数据就换地方）。
- `Token` 留空时按 `DataDir/token.txt` → `~/.cb-remote/token` 的顺序查找，命中就回写到这两处；都没有才生成新的。Hook 也读 `~/.cb-remote/token`，所以两边自动一致。
- 数据都在 `~/.cb-remote/data`：`events.ndjson`、`approvals.json`、`mode.txt`、`token.txt`。

Hook 侧环境变量：

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `CB_REMOTE_URL` | `http://127.0.0.1:5170` | 设为 `off` 可临时停用 |
| `CB_REMOTE_TOKEN` | 读文件 | 覆盖 `.cb-remote/token` |
| `CB_REMOTE_DISABLE` | — | `1` 彻底停用 |
| `CB_REMOTE_APPROVAL_TIMEOUT_MS` | `170000` | 等待远程审批 |
| `CB_REMOTE_TIMEOUT_MS` | `8000` | 普通上报超时 |
| `CB_REMOTE_DEBUG` | — | `1` 写 `hooks/../data/hook.log` |

## 常见问题

**浏览器显示"找不到与以下网址对应的网页"（HTTP 404）**
服务端在跑，但没找到 `wwwroot`。常见于直接运行 `bin/.../CbRemote.Server.exe` 而又没带上静态文件（旧版 csproj 不会把 `wwwroot` 复制到 bin，现已修正）。确认运行时列出 `root: 200`：

```powershell
Invoke-WebRequest http://127.0.0.1:5170/ -UseBasicParsing | Select-Object StatusCode
```

仍失败就重新 `dotnet build`，或改用 `dotnet run --project server/CbRemote.Server`。

**访问后跳令牌弹窗 / 401**
服务端与 Hook 用的令牌不是同一串。看服务端横幅里的"访问令牌"，或读 `~/.cb-remote/data/token.txt`，粘贴进弹窗；再对目标项目重跑一次 `.\hooks\install.ps1 -Target <项目>` 让 Hook 同步。

**改代码后页面没变**
静态资源带 `no-store`，正常刷新即可；浏览器缓存可用 Ctrl+F5。

## 验证

```powershell
# 服务端已启动的前提下
node scripts/smoke.mjs --url http://127.0.0.1:5170
```

冒烟测试会真实拉起 `cb-hook.mjs` 子进程，覆盖：普通写入不拦截、写入前后 diff、危险命令审批通过/拒绝、理由回传、远程意见注入（`UserPromptSubmit` 与 `Stop`）、`stop_hook_active` 防循环、模式 `off` 放行。

## 安全提醒

- 令牌等同于本机命令执行权限：只发给信任的人，别提交进仓库。`.cb-remote/token` 已被忽略。
- 审批卡片会展示命令与 diff（可能含文件内容），网页看板按"可远程审批"场景设计，**不要暴露到公网**。需要外网访问时请走 SSH 隧道或反代 + HTTPS。
- 监听 `0.0.0.0` 时 Windows 首次会弹防火墙提示；只想本机用就把 `Urls` 改成 `http://127.0.0.1:5170`。

## 目录

```
hooks/
  cb-hook.mjs            Hook 桥接脚本（Node 18+，无依赖）
  settings.example.json  可直接粘贴到 .codebuddy/settings.json 的模板
  install.ps1            安装/卸载到任意项目
server/CbRemote.Server/
  Program.cs             启动与 DI
  RemoteOptions.cs       配置与令牌解析
  Models.cs              载荷/事件/审批 DTO
  HookEndpoints.cs       7 个 hook 接收端点
  ApiEndpoints.cs        看板查询、SSE、审批、模式、git diff
  ApprovalService.cs     阻塞审批 + 超时回退
  DiffService.cs         unified diff（LCS + 上下文裁剪）
  SnapshotStore.cs       写入前后快照
  RiskPolicy.cs          模式判定与危险命令/敏感路径规则
  EventStore.cs          会话与事件（内存 + ndjson）
  SseHub.cs              SSE 广播
  FeedbackQueue.cs       远程意见队列
  TokenAuth.cs           /api 令牌校验
  wwwroot/               看板
scripts/smoke.mjs        端到端冒烟测试
docs/protocol.md         Hook 协议与 API 细节
```
