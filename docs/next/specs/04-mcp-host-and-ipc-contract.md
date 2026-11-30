# Snoop Next — MCP Host / IPC / 权限契约 v1.0

第一阶段已实现独立 Host 和启动器启停。SN-030 定义 Host 与 Probe 的首个请求契约。目标读取、命名管道传输、审计和授权沿用下列工程契约。

## 1. Transport 与部署决定

- **MCP Host 独立进程**，默认使用 .NET 10 + `ModelContextProtocol.AspNetCore`，允许有独立 .NET 11 发行版；UI 通过本机受认证控制通道启动/停止 Host。
- 默认 `Streamable HTTP`，固定路由 `/mcp`，绑定 `127.0.0.1` 的可配置端口。**不**绑定 `0.0.0.0`；不同用户会话不得互通。
- 实现时锁定一份 MCP 协议版本与 C# SDK 版本，并对官方 2026-07-28 规范建立兼容测试。`Mcp-Session-Id` 仅是协议会话字段，**不能当作已验证客户端身份**。
- 所有 HTTP 请求必须校验 `Origin`（若发送且不在允许范围 → HTTP 403），使用独立认证机制（如首次配对的本机受限令牌或经过验证的客户端身份/本机命名管道凭据），限制请求体/并发/速率。不要将本地回环绑定误认为“无需身份验证”。
- 可在未来提供 `stdio` 启动模式以供某些 MCP 客户端自动拉起，此模式仍经过同一权限引擎；不能通过 `stdout` 输出普通日志。
- Host 不加载目标进程的 `Visual`、`DependencyObject` 或 Snoop UI 控件程序集；IPC 用基本 JSON DTO。

当前 Host 使用锁定的 `ModelContextProtocol.AspNetCore 2.4.0`，覆盖 2026-07-28 的无状态
`server/discover`、只读 `list_processes`、经用户批准的 `request_attach`，以及附加后的只读 `get_visual_tree` 和
`inspect_element`、`get_properties`。Host 每次启动默认为只读。用户可在 Launcher 面板开启“允许请求写入”，将合规的 `set_property` 和 `invoke_element` 请求交给本地审查。
面板默认停止并预览
`http://127.0.0.1:39001/mcp`。用户手动启动时可以更改端口。
Windows 安装包和便携包包含 x86、x64、ARM64 Host，启用 MCP 需要对应架构的 ASP.NET Core Runtime 10。
服务启动时没有可用的客户端凭据。用户每次点击「配对客户端并复制配置」，启动器生成独立客户端 ID 和 32 字节随机令牌，
通过进程专用的匿名标准输入管道注册，收到确认后复制连接配置。本机客户端在每次请求中携带
`Authorization: Bearer …`。Host 在内存中保存活跃凭据的哈希，拒绝带 Origin 或非预期 Host 的请求，并在控制管道关闭后停止。
每次运行最多配对 16 个客户端。面板可逐个撤销，撤销确认后的新请求返回 HTTP 401。已经通过认证的只读请求仍可完成。
关闭面板保留配对，停止服务或启动器退出后所有令牌失效。配对配置只在创建时复制，剪贴板内容排除在 Windows 剪贴板历史和云同步之外。

官方参考：
- <https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/docs/specification/2026-07-28/basic/transports/streamable-http.mdx>
- <https://csharp.sdk.modelcontextprotocol.io/concepts/getting-started.html>
- <https://csharp.sdk.modelcontextprotocol.io/v2/concepts/transports/transports.html>

## 2. 会话、身份与句柄模型

```text
AuthenticatedClientPrincipal  # 由 Host 传输认证产生，不信任 tool 参数中的任意 clientId
  clientId: UUID
  displayName: string
  userIdentity: SID / trusted local principal
  connected: bool

TargetSession
  attachmentId: UUID           # 每次附加必新建，防 PID 复用
  pid: int
  processStartUtc: ISO-8601
  architecture: x86/x64/arm64
  runtime: string
  capabilities: string[]
  state: attached/exited/detached

ElementHandle
  opaque ID (随机、不可猜测、只对特定 attachmentId 有效)
  expires with TargetSession / weak target reference
```

- `clientId` 由认证层建立，不通过 tool 入参直接决定。
- 附加新目标必须显示 `进程名 + PID + 启动时间 + 进程路径/签名（可获取时） + 请求客户端` 的明确同意窗口。
- `ElementHandle` 在跨目标、断连、目标进程退出、重新附加、无效对象 GC 时失效。返回 `STALE_HANDLE` 而非凭显示名称自动匹配另一对象。
- 日志中的 token、敏感业务属性值、窗口文字和完整截图默认**不持久化**；按明确策略脱敏、保留执行结果、工具名称和目标实例指纹。

当前 MCP 面板在内存中显示最近 128 条活动，包括 `list_processes` 的结果和被拒绝的 MCP 访问。
每条记录仅含 UTC 时间、固定操作、固定结果、Host 生成的请求 ID，以及通过认证时对应的客户端 ID。
未通过认证的请求显示为未验证。工具响应的 `requestId` 可用于对照对应记录。
停止服务或关闭面板后仍可查看本次记录。再次启动或退出启动器会清空记录。Host 与启动器之间的审计队列有容量限制。
MCP 会话字段与客户端自报元数据不参与授权。面板同时记录附加审批的结果和关联 ID。

## 3. MCP v1 工具目录（工具名稳定、全部 snake_case）

| Tool | 权限 | 关键参数 | 结果 | 行为 |
|---|---|---|---|---|
| `list_processes` | Discovery | `query?`, `pageSize?`, `cursor?` | 进程摘要及分页 | 不自动附加，按 OS 权限与进程可见性过滤 |
| `request_attach` | Approval | `processId`, `processStartUtc`, `requestId` | 经过认证且通过读取验证的 Probe 会话 | 每个请求均需用户确认 |
| `get_visual_tree` | Read | `attachmentId`, `root?`, `depth`, `pageSize`, `cursor?` | 部分节点 + opaque handles | 有界返回，避免完整树倾倒 |
| `get_logical_tree` | Read | 同上 | 逻辑树节点列表 | 与 WPF 逻辑树一致 |
| `get_automation_tree` | Read | 同上 | 自动化模式元素摘要 | 受 UIA 能力与安全限制 |
| `inspect_element` | Read | `attachmentId`, `elementHandle` | 类型、名称、路径、bounds、capabilities | 不返回任意对象图/秘密 |
| `get_properties` | Read | `attachmentId`, `elementHandle`, `filter?`, `pageSize?` | 允许读取的属性值、值源、可写性与绑定状态 | 仅布局、可见性与交互状态属性 |
| `get_binding_diagnostics` | Read | `attachmentId`, `elementHandle?`, `limit?` | Binding 错误和来源 | 同步到 UI 诊断中心 |
| `capture_element` | ReadSensitive | `attachmentId`, `elementHandle?`, `maxWidth?` | image metadata + image content | 截图可能含敏感内容；单独开关与频率限制 |
| `set_property` | Write | `attachmentId`, `elementHandle`, `property`, `value`, `mode`, `requestId` | 改前/后值、值源、绑定保留和撤销能力 | 默认只读。符合条件的按钮文本可由用户选择仅本次允许或本次会话允许 |
| `invoke_element` | Write | `attachmentId`, `elementHandle`, `action`, `requestId` | 滚动请求派发结果 | 仅支持 `scroll_into_view`，每个新请求需要单次本地审批 |
| `detach_target` | WriteControl | `attachmentId`, `requestId` | 断开状态 | 用户可撤销，AI 控制操作需单独许可 |

工具参数和能力见上表。`screenshot`、`get_events`、`get_triggers`、`get_resources` 视 P4 工程能力扩展。

当前 `list_processes` 支持可选的 `query`、`pageSize`（默认 25，最大 100）和 `cursor`。它检查
当前桌面可见、未被 DWM 隐藏的标准 WPF 顶层窗口，并按 Windows 用户 SID 和会话筛选。每个候选返回
`pid`、可执行文件基本名 `name`、`processStartUtc` 和 `architecture`。架构无法确认时为 `unknown`。
搜索匹配进程名且忽略大小写。续页读取按 PID 排序的有限快照，游标绑定客户端本次配对和搜索词、一次使用、30 秒有效。
省略搜索词时沿用原搜索条件。不同客户端提交同一游标时返回 `STALE_HANDLE`，原客户端仍可续页。
CLR 类型过滤留待有低权限来源时接入。

已配对客户端调用 `request_attach` 时提交从 `list_processes` 得到的 PID 和精确 UTC 启动时间，
另带 1–128 字符的 ASCII 请求 ID（字母、数字、`_`、`.` 或 `-`）。启动器在独立窗口中显示可执行文件、
PID、启动时间、已认证客户端 ID 和 Host 生成的关联 ID。可执行文件路径仅在本机窗口显示。
批准后，Host 再确认客户端和目标进程实例。启动器复用现有检查器的启动流程，以当前 Windows 权限为批准的窗口打开检查器。
目标侧在该窗口的 WPF Dispatcher 上创建只读 Probe。Host 先确认 Probe 支持的能力，再验证带关联 ID 的一节点读取。
确认 Probe 就绪后，Host 通知启动器切换选择。
成功结果含 `attachmentId`，以及 `data.state = "attached"`、`processId`、`processStartUtc`、`architecture`
和 `capabilities = ["visual_tree", "inspect_element", "get_properties"]`。会话所有者可用返回的 `attachmentId` 调用这些只读工具。
旧版 Probe 声明其支持的能力。会话所有者请求其中缺少的能力时收到 `NOT_SUPPORTED`。

每次服务运行同一时间保留一个活跃 Probe 会话，归已认证的客户端注册所有。新的附加成功后替换原 Probe 会话。
撤销该客户端、停止服务、关闭检查器或目标退出都会关闭会话，检查器可在服务停止后继续供用户手动使用。

每个启动器同一时间处理一项审批或附加，审批上限 30 秒，后续检查器与 Probe 启动上限 20 秒。
待处理的附加、属性写入和元素操作共用一个审批名额。并发的有效请求收到 `CONSENT_BUSY`，原请求保持有效。
拒绝和关闭审批窗口都返回 `PERMISSION_DENIED`。客户端取消、凭据撤销、Host 停止和超时会撤下待办审批，
已失效的目标实例返回 `TARGET_EXITED`。启动器不可见或最小化时不会弹出审批窗口。
审计记录操作、结果、已认证客户端和 Host 生成的关联 ID。

## 4. 统一结果与错误模型

MCP Tool Result 使用 SDK 与对应规范要求的外层消息；工具的 `structuredContent`（如客户端支持）统一为：

```json
{
  "schemaVersion": "1.0",
  "requestId": "generated-or-client-supplied-id",
  "attachmentId": "ATTACHMENT-GUID",
  "ok": true,
  "data": { "items": [], "nextCursor": null },
  "error": null
}
```

失败示例（错误代码**不可翻译**）：

```json
{
  "schemaVersion": "1.0",
  "requestId": "b36a2e",
  "attachmentId": "ATTACHMENT-GUID",
  "ok": false,
  "data": null,
  "error": {
    "code": "STALE_HANDLE",
    "message": "Element handle belongs to a detached target",
    "retryable": false
  }
}
```

错误码：`UNAUTHENTICATED`, `CLIENT_DISCONNECTED`, `PERMISSION_REQUIRED`, `PERMISSION_DENIED`, `CONSENT_BUSY`, `TARGET_NOT_ATTACHED`, `TARGET_EXITED`, `TARGET_CHANGED`, `STALE_HANDLE`, `NOT_SUPPORTED`, `READ_ONLY_PROPERTY`, `INVALID_VALUE`, `TIMEOUT`, `CANCELLED`, `RATE_LIMITED`, `INSPECTOR_ERROR`。

所有 ToolError 要映射到 MCP 规定的 tool-level 错误或协议层错误，不把业务错误伪装 HTTP 500；客户端没有结构化支持时给简短文本摘要，避免泄漏业务机密。

## 5. 原生 IPC 约束（Named Pipes）

- 命名管道由 Windows 内核拒绝远程客户端。端点 ACL 允许创建端点的用户 SID，双方核对 Windows 会话，并将内核报告的两个进程 ID 与各自的随机数纳入双向 HMAC-SHA256 握手。
- 每条连接处理一次请求。创建方应随机生成管道名称和 32 字节密钥，通过受控通道交给通信双方。握手及帧使用独立用途标识，帧校验通过后才转交 Probe。响应由客户端确认后关闭连接。
- 生产附加使用独立的启动管道交换 32 字节随机密钥。目标与 Host 校验 Windows 内核报告的对端 PID、会话和进程创建时间。
  临时启动配置仅含会话定位信息与 Host 进程实例，文件保持只读共享直到帮助进程结束，并随最后一个句柄关闭而删除。
  启动管道在交换密钥后成为会话存续通道。目标侧持续使用同一 Probe 管道实例，每次请求重新认证，并在单次连接结束后等待下一次请求。
- 接入 Probe 后，断连或提前收到额外数据会取消在途读取。连接后的握手与收发最多等待五秒，Probe 自己的读取截止时间仍适用。
- 初始 [IPC 请求 Schema](contracts/ipc-envelope.schema.json) 定义 `protocolVersion`、`requestId`、`attachmentId`、`operation`、`deadlineUtc`、`payload` 六个必填字段。`protocolVersion` 固定为 `1.0`，`operation` 固定为 `get_visual_tree`。`requestId` 长 1–128，字符限于 ASCII 字母、数字、`_`、`.`、`-`。`attachmentId` 为非零连字符 UUID，`deadlineUtc` 使用以 `Z` 结尾的 UTC 时间，可带 1–7 位小数秒。
- 树读取 `payload` 必须提供 `depth`（0–6）和 `pageSize`（1–250）。这两个值采用十进制 JSON 整数字面量，不带小数或指数。可省略 `root` 和 `cursor`，也可显式传 `null`。非空值仅使用 ASCII 字母、数字、`_`、`-`，长度分别限制在 1–128 和 1–256。请求和 `payload` 都拒绝未定义字段。
- [元素摘要请求 Schema](contracts/ipc-inspect-element.schema.json) 使用相同版本、关联字段和截止时间。它的 `payload` 仅含 `elementHandle`，字符与树根句柄相同，长度限于 1–128。
- [属性读取请求 Schema](contracts/ipc-get-properties.schema.json) 使用相同版本、关联字段和截止时间。`payload` 包含 `elementHandle` 及可选的 `filter`、`pageSize`，范围与工具参数一致。
- 按钮文本写入使用同一关联 ID 的 `prepare_button_content` 和 `set_button_content`。准备操作只读取已批准元素的本地字符串，申请执行时还要发送审批展示的 `expectedBefore`。Probe 仅消费一次仍有效的匹配快照。
- 元素滚动使用同一关联 ID 的 `prepare_element_action` 和 `invoke_element`，载荷只包含 `elementHandle` 与固定的 `action` 值 `scroll_into_view`。准备阶段检查范围，执行阶段消费一次匹配的准备记录，并在目标 Dispatcher 上重新核对控件与期限。
- 请求编解码器限制 UTF-8 JSON 帧为 16 KiB，验证日期和时间是否真实存在，并根据接收方的 UTC 时钟和当前 `attachmentId` 校验截止时间与目标范围。只读 Probe 通过已认证的命名管道接收该帧，并在目标 Dispatcher 上读取真实 WPF 视觉树。
- 树读取可根据运行环境采用低于 Schema 上限的分页和深度预算。视觉树响应限制为 2 MiB，失败响应只携带关联字段和预定义错误码。截图另走有界的分块或二进制传输。
- IPC 线程不能直接触碰 WPF `DependencyObject`，须 marshal 到对应目标 `Dispatcher`。目标死锁/挂起时返回超时；禁止无限同步阻塞。
- 版本协商：`protocolVersion=1.0`；兼容扩展使用 capabilities；breaking changes 升大版本。旧 Probe 明确返回不支持，不猜测数据字段。
- 如果 UI 在目标进程中，不能把高权限审批绕过 Host 直接进入 Probe；所有来自外部 AI 的写入要带上经 Host 校验的最小能力授权上下文，Probe 也检查 attachmentId/operation。

## 6. 审批状态机

```text
Unconnected/Unauthenticated
    → Reject (no prompt)
Connected & tool read
    → authorized & target valid ? Execute : Reject
Connected & tool write
    → mode readonly ? Reject : PermissionPolicy
PermissionPolicy
    → active grant matches (client registration + attachment + element + write constraints) ? RevalidateAndExecute
    → no grant: PendingConsent (single pending per target/client policy)
PendingConsent
    → Deny / AllowOnce / AllowSession / Dismiss / Disconnect / HostStop / Timeout
AllowOnce
    → request parameter hash verified → consume once → RevalidateAndExecute
AllowSession
    → RevalidateAndExecute → activate scoped grant after successful write
RevalidateAndExecute
    → re-check client, attachmentId, target process start, tool, permission, requestId
    → Probe executes once and reports result → Audit
```

- **单次授权绑定完整请求**：客户端、目标 attachment、具体对象、属性/动作、参数摘要/Hash。用户点击 AllowOnce 后输入改变 → 原授权不得重用于新参数。
- **会话授权边界**　授权匹配已配对客户端、本次附加的窗口与进程实例、`set_property` 工具和同一按钮的 `Content`，仅允许符合 `preserve_binding` 的本地字符串写入。`invoke_element` 的新请求始终需要独立的单次审批。Host 同时保留一份授权，从首笔成功写入起有效十分钟，后续写入不会延长有效期。启动器显示授权范围和到期时间，可单独撤销并保留客户端配对。目标或附加会话失效、客户端撤销或重新配对、进入只读模式、Host 停止时均清除授权。清除授权会阻止新的免审批写入，并取消依赖该许可的在途请求。清除前已发到 Probe 的修改仍可能完成。
- **并发**：同一目标的一项待确认授权不能被覆盖；重复请求返回 `CONSENT_BUSY`；审批 Modal 必须给出请求 ID。
- **Replay**：写操作使用 `requestId` + request fingerprint + attachmentId 幂等缓存；同一请求不得执行两次，重试返回已有结果或可辨别未完成状态。
- **TOCTOU**：提交审批之后到实际写入期间可能退出，须执行前重新确认目标存活/句柄有效；若失败不写新目标、不复用同 PID。
- **截图**：默认只读但仍可泄漏隐私，应属于 `ReadSensitive` 并有单独允许开关；无需破坏已约定“默认只读”，但安全设置可更保守。

## 7. 典型 JSON 调用契约

**get_visual_tree**：

```json
{"attachmentId":"ee0309aa-80d1-4ad1-a1d8-658e4219ef21","root":null,"depth":2,"pageSize":100}
```

返回 `items[{handle,parentHandle,type,name,childCount,hasMoreChildren}]`, `nextCursor`, `capturedUtc`, `partial`。禁止返回未经截断的大量属性字符串。
每次请求包含非零的 `attachmentId`、`depth`（0–6）和 `pageSize`（1–250）。省略 `root` 或传入 `null` 时，从已批准窗口读取。

Host 在发出读取之前和返回结果之前都核对会话归属。未知、已关闭或属于另一客户端注册的会话统一返回 `TARGET_NOT_ATTACHED`，
且不返回树数据。撤销或替换会话会取消在途读取。每个会话同时受理一项读取，重叠请求返回 `RATE_LIMITED`。
审计只记录操作、结果、客户端和请求关联 ID。

当前 Probe 按深度优先顺序返回节点，所请求的根位于第 0 层且没有父句柄。名称和类型最多各 256 字符。
`hasMoreChildren` 表示本页未包含该节点的所有直接子项。`partial` 表示本次查询产生了续页，或深度限制省略了后代。
续页游标绑定当前附加会话、查询根和深度。成功生成一页后消耗上一个游标，页大小可在后续请求中调整。
如果续页在传输中超时或中断，Probe 可能已消耗游标。请从当前根重新发起分页。
游标只保存弱引用和遍历位置。续页发现当前位置的子项数量变化，或最近访问的子项已移动或移除时返回 `STALE_HANDLE`。
探测器最多保留 16 个游标和 4096 个活跃节点句柄。解析作用域根时最多向上检查 256 层。

每次读取最多使用两秒或请求剩余时间中的较短者。超时或取消可让调用方先结束等待。
若 WPF 正执行目标自身的视觉成员，须等该回调退出后才会受理下一次读取。

**inspect_element**：

```json
{"attachmentId":"ee0309aa-80d1-4ad1-a1d8-658e4219ef21","elementHandle":"opaque-handle-from-the-tree"}
```

传入同一会话的视觉树页所返回的句柄。结果包含 `elementHandle`、`type`、`name`、`path`、`pathPartial`、
`bounds` 和 `capabilities`。路径按作用域根到元素的顺序返回 `{type,name}`，最多保留离元素最近的 64 项，
发生截断时 `pathPartial` 为 `true`。边界以获批窗口为坐标系，单位为设备无关像素，无法计算时返回 `null`。
可作为子树根的元素会返回能力 `visual_tree`。视觉树已返回的更深节点仍可查看摘要，其能力数组为空。

Host 核对会话归属和 Probe 回包中的元素句柄。其他客户端、未知或失效会话返回 `TARGET_NOT_ATTACHED`。
当前会话中的未知或已脱离视觉树的句柄返回 `STALE_HANDLE`。元素摘要和树读取共享一个在途读取名额，
并共用 Probe 的 Dispatcher 截止时间。审计只记录操作、结果、客户端和请求关联 ID。

**get_properties**

```json
{"attachmentId":"ee0309aa-80d1-4ad1-a1d8-658e4219ef21","elementHandle":"opaque-handle-from-the-tree","filter":"width","pageSize":8}
```

返回 `elementHandle`、`items[{name,value,valueSource,isWritable,isDataBound}]` 和 `partial`。属性按名称序号排序。
`filter` 可省略或设为 `null`，非空值为 1–64 个 ASCII 字母、数字或下划线，按名称做不区分大小写的子串匹配。
`pageSize` 默认 16，最大 32。结果超过页大小时 `partial` 为 `true`，可缩小过滤范围或增大页大小。

Probe 只读取允许列表中适用于节点的 WPF 依赖属性。允许的属性包括 `ActualHeight`、`ActualWidth`、`ClipToBounds`、`FlowDirection`、`Height`、`HorizontalAlignment`、
`IsEnabled`、`IsHitTestVisible`、`IsVisible`、`MaxHeight`、`MaxWidth`、`MinHeight`、`MinWidth`、`Opacity`、
`SnapsToDevicePixels`、`UseLayoutRounding`、`VerticalAlignment`、`Visibility` 和 `Width`。
`UIElement3D` 支持 `IsEnabled`、`IsHitTestVisible`、`IsVisible` 和 `Visibility`，无适用属性的节点返回空列表。
`valueSource` 是 WPF 基础值来源，`isWritable` 表示依赖属性元数据允许写入，`isDataBound` 表示存在数据绑定。
属性值为有限数值、布尔值或 WPF 枚举名。未指定或无界的数值、动画值和非绑定表达式值返回 `null`，仍保留该属性的元数据。
属性读取范围排除文本、内容、标签、数据上下文、自定义属性和绑定表达式。

属性查询沿用元素摘要的授权、失效、并发及截止时间规则。审计记录操作、结果、客户端和请求关联 ID。

**set_property**：

```json
{"attachmentId":"ee0309aa-80d1-4ad1-a1d8-658e4219ef21","elementHandle":"opaque-handle","property":"Content","value":{"type":"string","value":"完成"},"mode":"preserve_binding","requestId":"9ff0f030-2fd8-4c04-878d-eb4019d0d405"}
```

默认只读策略在处理参数、查找附加或联系 Probe 前返回 `PERMISSION_DENIED`，`attachmentId` 和 `data` 为 `null`，`retryable` 为 `false`。
开启“允许请求写入”只影响本次 Host 运行，模式切换使用启动器私有控制通道并等待 Host 确认。

开启后，Host 校验配对、会话归属和已签发元素句柄。审查值支持最长 256 字符的 `string`、有限 `double`、`boolean` 和 `null`。
启动器核对已批准的 WPF 窗口实例，显示进程、已验证客户端、元素、属性、值类型、拟写入值、写入方式和 Host 关联 ID。
拒绝、关闭窗口或按 Escape 会返回 `PERMISSION_DENIED`，保留目标属性和绑定。关闭写入请求模式、客户端撤销、Host 停止、目标会话失效或超时会撤下待审请求。
待审期间目标退出时，Host 返回同一关联 ID 的 `TARGET_EXITED`。Host 停止时，客户端收到 `CANCELLED` 或连接关闭。重新附加后必须使用新会话签发的元素句柄。
审计仅记录操作、结果、认证客户端和 Host 关联 ID。拟写入值只通过启动器私有控制通道传送。

当前可执行的写入范围为标准 WPF `Button.Content` 的本地字符串，使用 `preserve_binding`。原值和请求值最多各 256 个 UTF-16 代码单元。
启动器显示原值和请求值，用户选择“仅本次允许”或“本次会话允许”后，Host 再核对会话，Probe 再核对元素范围、值来源和原值。原值发生变化时返回 `TARGET_CHANGED`。
执行结果返回 `before`、`after`、`valueSource`、`bindingPreserved` 和 `canUndo`。修改进入本地检查器的现有属性编辑历史，可通过检查器撤销。

审批消费后，Host 在当前配对与附加会话中保留最多 128 条结果。相同 `requestId` 和参数回放原结果，提交不同参数复用该 ID 返回 `INVALID_VALUE`。
回放使用新的审计关联 ID。传输中断导致结果无法确认时，回放保留该结果且不会重发修改。有效授权范围内，使用新 `requestId` 的请求会重新读取原值、校验快照并单独审计，无需再次提示。范围外的请求按常规会话与审批规则处理。

**invoke_element**

```json
{"attachmentId":"ee0309aa-80d1-4ad1-a1d8-658e4219ef21","elementHandle":"approved-button-handle","action":"scroll_into_view","requestId":"scroll-1"}
```

Host 先核对已配对客户端和附加范围，再由 Probe 检查目标为已加载、可见且启用的原生 WPF Button，并位于该附加范围内的 ScrollViewer 中。Launcher 在本地审批窗口显示客户端、目标实例、元素和滚动动作。
单次批准后，Probe 派发 WPF 的滚动请求。成功响应的 `data` 为 `{"action":"scroll_into_view","dispatched":true}`，表示已调用 WPF 滚动 API，最终位置由应用布局决定。此操作无撤销记录。
重放同一调用 ID 和参数返回已记录结果。跨工具复用调用 ID 返回 `INVALID_VALUE`。审计记录固定的操作、结果、客户端 ID 和关联 ID。

## 8. 生产级测试要求

| ID | 场景 | 预期 |
|---|---|---|
| SEC-01 | 外部网页发起跨 Origin 请求 | 403 或策略拒绝 |
| SEC-02 | 未认证/离线客户端请求任何工具 | 拒绝 + 审计，不显示批准弹窗 |
| SEC-03 | 默认只读 `set_property` 和 `invoke_element` | 被拒，原值和滚动位置保持不变 |
| SEC-04 | 同一个待审批请求期间重复写/请求附加 | 返回 CONSENT_BUSY，不能覆盖已有弹窗 |
| SEC-05 | 仅本次授权修改后，再重复相同写入请求 | 无新许可的独立操作再次需要授权；相同 requestId 幂等返回，不重复执行 |
| SEC-06 | 会话授权更换 clientId、attachmentId 或 tool | 拒绝；新目标不得复用旧授权 |
| SEC-07 | 目标退出/断开/同 PID 重新附加 | STALE_HANDLE；旧许可失效 |
| SEC-08 | 允许后、执行前目标断开 | 操作取消、不修改新目标、审计有原因 |
| SEC-09 | 无限树/截图大图/连续调用 | 强制限流、分页或大小上限，不阻塞 WPF UI |
| SEC-10 | IPC 对端假冒/不同用户 SID | 连接被拒；HTTP token 不写日志 |
| SEC-11 | 用户从 UI 停止 MCP Host | 端口关闭、pending 请求拒绝、授权全撤销 |
| SEC-12 | 用户在只读模式触发截图 | 若禁用敏感读取，单独拒绝并提示 |

## 9. 任务划分（依赖）

1. `Snoop.Bridge.Contracts`：模型 + schema + 序列化 round-trip + 版本。
2. `InspectionFacade`：复用现有树、属性、诊断；有界 Dispatcher 操作。
3. `Probe`：Named Pipes 与安全句柄表 + 断连取消。
4. `McpHost`：身份认证 + 读工具 + 启停 + 审计。
5. `PermissionService`：待批准请求、一次性/会话授权 + 幂等 + 审批 UI。
6. `Write/Automation`：受控修改与交互，最后开放。

不要在第一阶段实现所谓“AI 可以执行任意 C# 方法”或“任意代码注入”，这不是所批准的工具范围。
