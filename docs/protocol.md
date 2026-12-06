# 协议说明

## 1. Hook 事件映射

CodeBuddy 通过 stdin 传 JSON、读 stdout/退出码决定行为，字段是 snake_case。

| Hook 事件 | 本地脚本行为 | 服务端端点 | 输出 |
| --- | --- | --- | --- |
| `SessionStart` | 上报 | `POST /api/hooks/session-start` | 无 |
| `UserPromptSubmit` | 上报并注入远程意见 | `POST /api/hooks/prompt` | `hookSpecificOutput.additionalContext` |
| `PreToolUse` | 上报 → **阻塞等待审批** → 输出决定 | `POST /api/hooks/pre-tool-use` | `permissionDecision` |
| `PostToolUse` | 上报执行结果与实际 diff | `POST /api/hooks/post-tool-use` | 无 |
| `Stop` | 有远程意见时要求继续 | `POST /api/hooks/stop` | `stderr` + 退出码 `2` |
| `SessionEnd` | 上报 | `POST /api/hooks/session-end` | 无 |
| `PreCompact` | 上报 | `POST /api/hooks/pre-compact` | 无 |
| 其他事件 | 兜底上报 | `POST /api/hooks/event` | 无 |

上报体 = 原始 hook JSON + `cwd` + `client{host,platform,version,app}`。超过 6 MB 时丢弃 `tool_input` / `tool_response` 细节后重发。

## 2. PreToolUse 决策

服务端按当前模式判定是否拦截。**不拦截**时不返回任何决定（`{intercepted:false}`），交给 IDE 原有权限逻辑，Hook 脚本 stdout 输出空 → 退出码 0。

拦截时服务端挂起请求等待网页决定，Hook 脚本按结果输出：

| 远程决定 | 服务端返回 | Hook stdout | 效果 |
| --- | --- | --- | --- |
| 通过 | `decision:"allow"` | `permissionDecision:"allow"` + 理由 + `systemMessage` | 跳过本地权限弹窗直接执行 |
| 拒绝 | `decision:"deny"` | `continue:false`、`permissionDecision:"deny"`、`stopReason` | 工具不执行，理由回给模型 |
| 超时（150s） | `decision:"ask"` | `permissionDecision:"ask"` + `systemMessage` | 回退到 IDE 本地确认 |

`systemMessage` 会写明"远程已通过 / 已拒绝 / 未及时响应"、工具名和看板地址，用来解释"为什么会停一会儿"。等待期间 stdout 必须保持为空，所以这段时间内 IDE 侧只能看到工具调用挂起——真正的提示在网页看板上（标题角标、弹窗、声音）。

因为 `.codebuddy/` 属于敏感路径，**本仓库自己的 Hook 会拦截对 `.codebuddy/settings.json` 的写入**：自举时先把模式设为 `off`、或停掉服务端让 Hook 快速放行，再改配置。

拒绝时同时给 `continue:false` 与 `permissionDecision:"deny"`，是为了兼容按 `continue` 判断的运行时。

### 差异来源

`PreToolUse` 时服务端按 `file_path`（兼容 `path` / `target_file` / `filePath`）保存文件快照，并在写入前用工具参数生成**预览 diff**：

- 编辑类工具（`Edit`、`replace_in_file`、`str_replace_editor`、`apply_patch`…）：优先用 `diff`/`patch`；否则取 `old_str` + `new_str`（也认 `old_string`/`new_string`/`search`/`replace`）在现有内容里定位替换。
- 写入类工具（`Write`、`write_to_file`、`create_file`…）：取 `content`/`code`/`text`/`file_content` 与现有内容对比。

`PostToolUse` 时用落盘后的真实内容与快照对比，得到**实际改动**（不依赖工具参数，因而对任何写入方式都成立）。

## 3. 远程意见注入

网页 `POST /api/sessions/{id}/instruct` 把文本压入该会话的队列。队列在下一次：

- `UserPromptSubmit` → `additionalContext`（并入用户这条消息的上下文）；
- `Stop` → stderr + 退出码 `2`（要求 AI 继续）。

`Stop` 载荷里 `stop_hook_active:true` 时跳过注入，避免"AI 结束 → 注入 → AI 结束"死循环。

## 4. 看板 API

全部 `/api/*`（除 `/api/health`）需令牌：`X-CB-Token: <token>`、`Authorization: Bearer <token>` 或 `?token=`（SSE 用查询串）。校验用定时比较。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/health` | 免鉴权存活探测 |
| GET | `/api/snapshot?sessionId=` | 服务信息 + 会话列表 + 最近 400 条事件 + 审批（待定 + 最近 20）+ 意见计数 |
| GET | `/api/stream?token=` | SSE，事件名：`hello`、`event`、`session`、`approval`、`approval.update`、`mode` |
| POST | `/api/approvals/{id}/decide` | `{approve, reason}`；已结束返回 409 |
| POST | `/api/sessions/{id}/instruct` | `{text}`；空文本 400、未知会话 404 |
| POST | `/api/mode` | `{mode}` ∈ `off/risky/writes/all`，非法 400 |
| POST | `/api/admin/clear?confirm=true` | 清空会话与事件；有待审批且未确认时 409 |
| GET | `/api/workspace/git-diff?sessionId=` | 工作区 `git diff` + `git diff --cached` |

## 5. 事件类型

`session.start`、`session.end`、`prompt`、`tool.pre`、`tool.post`、`approval.requested`、`approval.approved`、`approval.denied`、`approval.expired`、`remote.instruction`、`remote.instruction.queued`、`compact`、`hook.event`。

字段：`id`(自增)、`sessionId`、`type`、`category`(`write`/`bash`/`approval`/`message`/`session`)、`toolName`、`title`、`summary`、`content`、`filePath`、`diff`、`output`、`body`(原始载荷)、`approvalId`、`additions`、`deletions`、`at`、`cwd`、`host`。

事件追加写入 `~/.cb-remote/data/events.ndjson`（`Remote:DataDir` 可改），启动时回放最近 3 万行；每会话内存上限由 `MaxEventsPerSession` 控制。

## 6. 已知限制

- Hook 里 `PreToolUse` 是同步阻塞的：远程决定慢，工具调用就慢（上限 150 秒）。断网时靠 1.5 秒存活探测快速放行。
- 大文件（> `SnapshotMaxBytes`）或二进制文件不做 diff，只展示工具参数。
- `Notification` / `SubagentStop` 走兜底端点，只记录不控制。
- 只读工具不上报，时间线里不会出现 `Read`/`Grep`。
