# 独立 UI Automation 后端原型

原型通过 MCP Host 访问仓库自带的 WinForms 测试程序。Host 启动测试程序和独立 UIA Worker，将发现范围绑定到该测试进程的 PID 和创建时间。Worker 在当前交互桌面枚举可见窗口，在无窗口的 COM MTA 线程调用 Windows UI Automation。测试程序保留自己的 WinForms 消息循环。

默认启动方式保留原有 MCP 工具。验证脚本通过启动参数 `--uia-fixture` 显式启用原型。回环认证和本地控制通道沿用 Host 的机制，附加审批包含精确的 HWND、PID 和进程创建时间。本轮验收范围为仓库自带的测试程序。

## Windows 实机验证

在已登录的 Windows 桌面打开 PowerShell 7.2 或更新版本。使用仓库 `global.json` 指定的 .NET 10 SDK，安装对应架构的 .NET Desktop Runtime 和 ASP.NET Core Runtime。以下命令在仓库根目录执行。

```powershell
$out = Join-Path $PWD 'output/uia-prototype'
dotnet publish Snoop.McpHost/Snoop.McpHost.csproj -c Release -o "$out/host"
if ($LASTEXITCODE) { throw 'MCP Host publish failed.' }
dotnet publish Snoop.Uia.Worker/Snoop.Uia.Worker.csproj -c Release -o "$out/worker"
if ($LASTEXITCODE) { throw 'UIA Worker publish failed.' }
dotnet publish Snoop.Uia.Fixture/Snoop.Uia.Fixture.csproj -c Release -o "$out/fixture"
if ($LASTEXITCODE) { throw 'UIA fixture publish failed.' }

./scripts/Test-UiaPrototype.ps1 `
  -HostPath "$out/host/Snoop.McpHost.exe" `
  -WorkerPath "$out/worker/Snoop.Uia.Worker.exe" `
  -FixturePath "$out/fixture/Snoop.Uia.Fixture.exe"

dotnet publish Snoop.Host.SettingsSmoke.Fixture/Snoop.Host.SettingsSmoke.Fixture.csproj `
  -c Release -f net10.0-windows -o "$out/wpf-fixture"
if ($LASTEXITCODE) { throw 'WPF fixture publish failed.' }
./scripts/Test-McpHost.ps1 `
  -HostPath "$out/host/Snoop.McpHost.exe" `
  -WpfFixturePath "$out/wpf-fixture/Snoop.Host.SettingsSmoke.Fixture.exe"
```

原型脚本充当本地审批控制器，以自动化断言验证准入、拒绝和本次允许。写入是否发生由 WinForms 测试程序记录的独立状态验证。验证项包括进程范围、伪造窗口、跨客户端隔离、树分页、控件属性和 Pattern、只读模式、审批前状态、Invoke、Value、Toggle、动作回放、元素失效和关闭服务。原有 Host 脚本使用默认启动方式验证 MCP 回归。

将 `-WorkerPath` 指向执行操作后返回空成功回包的旧版 Worker，或同时返回错误和回执的测试 Worker，并加上 `-ExpectInvalidActionReceipt`。脚本确认测试程序只执行一次 Invoke、Worker 已关闭，且相同请求 ID 的回放仍返回 `ACTION_OUTCOME_UNKNOWN`。

在 UIA 验收命令中加入 `-TestHostCrashCleanup`，脚本会在批准附加后只强制结束 Host，并检查测试程序和会话 Worker 是否在 5 秒内退出。将 `-WorkerPath` 指向发出附加成功回包后停止读取管道的测试构建，可覆盖 Worker 无法处理管道关闭的情形。

## MCP 调用

| 工具 | 请求 | 结果 |
| --- | --- | --- |
| `list_uia_windows` | 无参数 | 原型允许访问的测试窗口及其进程实例 |
| `request_uia_attach` | `processId`、`processCreationTime`、`windowHandle` | 本地批准后生成会话 ID、根句柄和能力列表 |
| `get_automation_tree` | `attachmentId`、`depth`、`pageSize`，可选 `root`、`cursor` | Control View 子树分页，深度 0–6，每页 1–50 项 |
| `inspect_uia_element` | `attachmentId`、`elementHandle` | 控件标识、名称、类型、框架、当前状态和支持的 Pattern |
| `invoke_uia_element` | `attachmentId`、`elementHandle`、`action`、`requestId`，`set_value` 须提供 `value` | 审批后派发 `invoke`、`set_value` 或 `toggle` |

`processCreationTime` 和 `windowHandle` 使用发现响应中的十进制字符串。续页沿用初始查询的根、深度和页大小，成功后消耗游标。重新读取时，仍处于查询范围内的同一 UIA 元素会复用句柄。会话归已配对的客户端所有。附加被替换、客户端被撤销或目标退出后，原会话句柄失效。

## 本地审批控制通道

原型使用本地控制进程和 Host 的重定向标准输入、标准输出交换审批，不在启动器面板展示原型审批。控制进程先通过标准输入发送 `CONTROL1`。Host 在标准输出发出提示，控制进程核对完整请求后从同一标准输入返回决定。字段以 Tab 分隔，每帧占一行，`request`、`client`、`attachment` 使用 `N` 格式 GUID。

| 场景 | Host → 本地控制进程 | 本地控制进程 → Host |
| --- | --- | --- |
| 附加 | `UIA_ATTACH_PROMPT1`, `request`, `client`, `pid`, `creation`, `hwnd` | `ATTACH_RESULT1`, `request`, `Approved` 或 `Denied` |
| 动作 | `UIA_ACTION_PROMPT1`, `request`, `client`, `attachment`, `pid`, `creation`, `hwnd`, `elementHandle`, `action`, `preview` | `WRITE_RESULT1`, `request`, `ApprovedOnce` 或 `Denied` |

`preview` 是 Base64 编码的 UTF-8 JSON，包含元素名称、AutomationId、ControlType、当前状态和拟写入的值。回环 MCP 客户端只提交工具请求；它需要本地控制进程返回决策才能完成附加或动作。

## 写入与故障边界

- Host 默认只读。开启写请求后，新动作各需一次本地审批。会话授权仅适用于已有 WPF 功能。审批与回放绑定已配对客户端、附加会话、元素、动作和参数。相同请求 ID 携带不同参数会被拒绝。
- Worker 在审批前检查 Pattern 和控件状态，并在执行前重新确认元素身份和状态。密码控件不提供 Value 或写入，Value 写入要求控件可编辑。
- 每次 Worker 请求有 5 秒等待上限。发现请求持有临时 Worker。已附加会话单独持有一个 Worker，在目标退出或会话关闭时释放。Host 收到匹配本次准备令牌的动作回执后才报告已派发。通信开始后若超时，或回执缺失、不匹配、与错误状态矛盾，Host 终止对应 Worker，关联的元素句柄和游标随之失效。收到 `ACTION_OUTCOME_UNKNOWN` 时，先通过测试程序状态核对动作是否已生效。重复执行可能导致 Invoke 或 Toggle 再次产生副作用。
- 原型 Host 持有一个私有的 Windows Job Object，包含它启动的测试程序和所有 UIA Worker。Host 确认测试程序已加入 Job 后才通知它创建窗口。Host 退出时 Windows 会终止 Job 中仍在运行的子进程，即使 Worker 无法处理管道关闭。
- 审核通过代表允许调用目标控件的 Pattern。操作是否改变应用状态，由 Provider 行为和目标应用决定。

## 单窗口只读模式

本地控制进程以 `端口 --uia-readonly HWND Worker绝对路径` 启动 MCP Host，并使用前述重定向管道发送 `CONTROL1`。`HWND` 是由操作者选中的可见顶层窗口句柄，使用十进制。目标必须属于本地用户和当前交互会话。Host 记录窗口所属进程实例，配对客户端只能发现该窗口，附加仍需本地批准。

该模式提供 `list_uia_windows`、`request_uia_attach`、`get_automation_tree` 和 `inspect_uia_element`。读取限于选中窗口的同进程 Control View 子树。元素详情包含可用 Pattern 和 Provider 提供的标签，省略控件的 Value 和 ToggleState。窗口标题和元素名称仍可能包含应用提供的文本。Host 退出时释放 Worker，目标应用继续运行。

在 Windows 实机验收命令中加入 `-TestReadOnlyWindow`，可用两个在 Host 外独立启动的 WinForms 测试窗口重跑选窗隔离、附加审批、跨客户端读取、写入拒绝和退出清理。浏览器中由其他进程提供的节点需要单独验证和支持。

## 本地窗口快照

发布上述 Host 和 Worker 后，将 `$targetProcessId` 设为交互式 Windows 桌面上目标应用的进程 ID。以下示例对应用的可见主窗口生成一次 JSON 快照。

```powershell
$hwnd = (Get-Process -Id $targetProcessId).MainWindowHandle.ToInt64()
& "$out/host/Snoop.McpHost.exe" --uia-snapshot "$hwnd" "$out/worker/Snoop.Uia.Worker.exe" 2 200
```

最后两个参数可省略。树深度默认为 2，可设为 0 至 16。`depth=0` 只读取根节点。交互式 MCP 的 `get_automation_tree` 深度范围仍为 0 至 6。最多输出 200 个节点，可指定更小的上限。节点上限导致剩余节点未返回时，`data.truncated` 为 `true`。读取请求的总期限为 20 秒。输出包含窗口句柄、进程实例、窗口标题、类名和同进程 Control View 元素元数据。元素 ID 仅在该快照内用于描述树关系。输出省略控件即时值和开关状态。

命令写出一条 JSON。成功时退出码为 0。参数错误为 2，窗口不可用或读取失败为 1，原因见 `error.code`。Host 结束后目标应用继续运行。

在 Windows 实机验收命令中加入 `-TestWindowSnapshot`，使用两个独立 WinForms 测试窗口验证目标范围、分页、父子关系、截断、错误和目标生命周期。

## 浏览器本地快照

Chromium 浏览器的文档可能位于窗口树的较深位置。从本地命令行显式指定深度 16，可以读取由选中目标进程提供、且位于节点预算内的网页控件。可见的控件仍取决于浏览器版本和 UIA Provider。

```powershell
& "$out/host/Snoop.McpHost.exe" --uia-snapshot "$hwnd" "$out/worker/Snoop.Uia.Worker.exe" 16 200
./scripts/Test-UiaBrowserSnapshot.ps1 -HostPath "$out/host/Snoop.McpHost.exe" -WorkerPath "$out/worker/Snoop.Uia.Worker.exe" -BrowserPath "$browserExecutable"
```

使用同一次发布的 Host 和 Worker。运行验收脚本前，将 `$browserExecutable` 设为已安装的 Chrome 或 Microsoft Edge 可执行文件路径。脚本启动带临时配置目录的浏览器并加载合成页面，验证文档及命名控件、输入值省略、窗口身份和浏览器存活。

Chromium 在窗口被遮挡时可能把页面渲染子窗口移出原窗口的树。此时，快照可能只包含浏览器框架控件。对日常启动的浏览器，如果缺少文档节点，请激活所选窗口，切换到目标标签页并让窗口露出后重新获取快照。 [Chromium 窗口遮挡跟踪](https://github.com/chromium/chromium/blob/main/docs/windows_native_window_occlusion_tracking.md)

验收脚本只给临时测试实例传入 `--disable-backgrounding-occluded-windows`。本机 Chrome 158 和 Edge 153 的对照测试中，加上该参数后，后台测试窗口的页面文档同时出现在原生 UIA 树和快照里。 [Chromium 渲染子窗口处理](https://chromium.googlesource.com/chromium/src/+/main/content/browser/renderer_host/render_widget_host_view_aura.cc#857)

## 资源管理器本地快照

资源管理器窗口可以用同一个 `--uia-snapshot` 命令读取。输出可包含当前目录中可见的文件和子目录控件。当 UIA Provider 未提供可识别的控件类型时，该节点的 `controlType` 是空字符串，其余元数据仍可读取。

```powershell
./scripts/Test-UiaExplorerSnapshot.ps1 -HostPath "$out/host/Snoop.McpHost.exe" -WorkerPath "$out/worker/Snoop.Uia.Worker.exe"
```

在启用资源管理器的交互式 Windows 桌面运行验收。脚本新建只含合成文件的目录，验证新窗口的身份、目录项和快照结束后的窗口存活。清理只针对本次测试打开的窗口和创建的目录。

## 跨进程子树提示

`data.foreignProcessSubtreeSkipped` 为 `true` 时，Worker 在快照的实际遍历中遇到并跳过了至少一个属于其他进程的 UIA 子树。输出只包含选中进程的控件。`false` 表示本次遍历未观察到此情况。`null` 表示 Worker 未提供该信息，例如使用了旧版 Worker。

此提示包含翻页时的预读，受请求深度和节点预算限制。深度为 0 时只读取根节点。UIA 未提供有效进程 ID 的子树仍会被过滤。`data.truncated` 继续表示节点预算导致的截断。

`-TestWindowSnapshot` 用两个测试进程构造跨进程父子窗口，验证控件过滤和分页提示。

使用启用站点隔离的 Chrome 158 和 Edge 153 验收跨站 iframe 时，iframe 按钮由所选浏览器进程通过 UIA 提供，因此仍能出现在快照中。字段只依据 UIA 提供的进程 ID 判断子树归属。 [Chromium 的多进程无障碍架构](https://chromium.googlesource.com/chromium/src.git/+/HEAD/docs/accessibility/overview.md#site-isolation_out_of-process-iframes)
