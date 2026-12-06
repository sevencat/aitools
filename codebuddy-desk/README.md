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
- **手机扫码配对**：点「手机扫码配对」直接出二维码，内容是官方格式的 `octopus://pair?v=1&id=…&fp=…&t=…&n=…&a=…`。

## 手机怎么连（扫码 / octopus://pair 链接）

顶部工具栏点「手机扫码配对」，**弹出一个对话框**显示二维码与完整链接：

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

```
┌─ 工具栏（横向一行）：刷新实例 | 启动 Octopus | 连中继 | 手机扫码配对 | 标识[____] 保存 | 打开配置目录 | 退出 ─┐
├─ 状态行：实例数 / 客户端数 · Octopus 端口与设备 id · 中继状态 · 配置位置提示                              ─┤
├─ 配对请求（有设备等确认时出现：六位码 + 允许按钮）                                                        ─┤
└─ 标签页：每个 IDE 实例一页（会话列表 / 消息 / 待审批 / 输入框）                                           ┘
```

工具栏是横向排开的（`StackPanel.Orientation(Horizontal)`）；`StackPanel` 默认纵向，第一版没设方向所以成了竖排。

二维码不占主窗口空间，点按钮弹**独立对话框**（`Window.ShowDialog(owner)`），可「换个二维码」或关闭。

## 标识（服务器与手机端看到的设备名）

工具栏里有「标识」输入框，缺省 **`cbd-<机器名>`**，例如 `cbd-DESKTOP-272I8QA`。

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

## 消息文本不乱码（刻意避开的坑）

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

- 字符串值**原样输出**，不做 JSON 转义；
- 多行值换行缩进显示（文件内容就是这样）；
- 非字符串值（嵌套对象/数组）才序列化，且用 `UnsafeRelaxedJsonEscaping`，不再转义中文与尖括号；
- 单条总长超过 700 字符截断，避免一条消息过长。

## 手机看不到？先看这一条

Desk 默认只开局域网 host。**手机走的是 Octopus 服务器（中继），不是局域网**，所以必须点「连中继（手机可连）」：

1. 点按钮，窗口会显示 `中继登录：打开 https://octoterm.si/device?code=XXXX-XXXX 并输入 XXXX-XXXX`；
2. 用**手机端同一个账号**在浏览器里确认（不是同一账号手机就永远看不到这台机器）；
3. 状态变成「已上线，手机可连」后，手机端刷新设备列表即可看到 "CodeBuddy Desk"。

注意：

- 第一次必须人工确认一次，之后 exe 同目录的 `relay-session.json` 记住令牌，自动续期；
- **不要复用 Octopus 桌面版的登录态**：桌面版把 relay-session 存在凭据管理器里，刷新令牌只能消费一次，被这边用掉后桌面版下次刷新会被服务端判成"被盗"而强制退出。Desk 刻意用自己的一份；
- 手机连进来时若要配对，窗口会显示六位码，点「允许」放行（`--relaycheck` 无人值守模式才会自动放行）。

## 多实例是怎么支持的

**一个实例一条连接。** `IdeInstanceScanner` 扫出所有存活实例，每个实例建一个 `IdeConnection`；
每条连接做 `bridge/initialize → conversation/list → conversation/attach`，最多同时订阅 8 个对话。
事件按 `(pid, conversationId)` 归到 `DeskModel`，界面只读 `DeskModel.Snapshot()`。

**Octopus 那边每个实例是一个项目。** 项目 id 是 `ide:<pid>`，item id 是 `<pid>:<conversationId>`，
所以多开窗口不会撞 id。设备看到的项目名就是该 IDE 的工作区文件夹名。

## 协议要点（为什么不需要重写 Octopus）

| 层 | 用谁的实现 |
| --- | --- |
| IDE 本地管道、JSON-RPC、会话/审批 | 自己写（`IdeConnection`），协议见 `docs/octopus-host-proxy.md` 第一节 |
| 设备身份、配对、访问密码、安全通道、帧 | `Octopus.Remote`（官方库） |
| host 监听、方法分派、ACP 数据结构 | `Octopus.Remote.Host`（官方库） |

本项目只实现 `IHostWorkspace`（`DeskWorkspace`），把 `DeskModel` 里的消息/审批翻译成 ACP 条目。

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

# host + 中继：把登录验证码写进 relaycheck.log，等浏览器确认（最多 30 分钟）
.\bin\Debug\net11.0\CodeBuddyDesk.exe --relaycheck
```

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
| 工具栏方向 | ✅ `toolbar.orientation=Horizontal` |
| 依赖裁剪 | ✅ MewUI DLL 9→3，全部 DLL 17→7；Direct2D 下界面/二维码/弹窗/发布版均正常 |
| 字号 | ✅ 出厂 12/11/14/18/22 基线高 28 → 生效 14/12/16/20/24 基线高 32；字体 `Microsoft YaHei UI` |

## 已知限制

1. **标签页内的布局仍是单列**：会话列表、消息、待审批、输入框垂直排列；消息区固定 430 高可滚动。
2. **一条连接最多 8 个对话**：IDE 侧上限；更多对话需要再开一条连接。
3. **轮询而非推送**：界面 250ms 拉快照，Octopus 侧 400ms 拉 diff，延迟可接受但不顺滑。
4. **删掉 `device-key.json` 会换设备 id**：密钥在 exe 同目录，删掉文件（或换电脑、换文件夹）就是新身份，手机端要重新配对。
5. **配对要人点「允许」**：窗口里显示六位码；`--hostcheck` / `--relaycheck` 才会自动放行（仅测试用）。
6. **文件只读**：Octopus 客户端能浏览项目目录，不能写；改动让 IDE 里的 AI 做。
7. **只留 32 条**：老消息丢弃后不再恢复（IDE 侧仍有完整记录，重新 attach 也只会再取最近 32 条）。
