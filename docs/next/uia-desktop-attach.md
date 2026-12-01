# 非 WPF 窗口的 UIA 检查

在 Snoop 启动器的目标类型中选择 UIA，再选中窗口并点击「附加」。列表按当前桌面的可见顶层窗口展示，同一个进程的多个窗口可以分别选择。附加时校验窗口属于当前用户和会话，并将会话绑定到所选窗口、进程 ID 和进程创建时间。

## 检查器

UIA 检查器提供控件树、节点详情、刷新和断开。详情展示控件名称、类型、AutomationId、状态和支持的 UIA Pattern。选中可操作的控件时，可修改输入值、调用按钮或切换开关。WPF 专用树、属性编辑、绑定、资源、事件、预览及放大入口在 UIA 模式中隐藏。 [UIA 写入与执行](uia-desktop-actions.md)

UIA Worker 读取该窗口的同进程 Control View。应用的 UIA Provider 决定可读内容。结束会话时释放 Snoop 启动的后台组件，目标应用继续运行。

Windows 便携 ZIP 和 MSI 包含 UIA Worker。运行 UIA 检查需要与 Windows 原生架构匹配的 .NET Desktop Runtime 10 和 ASP.NET Core Runtime 10。打开 Launcher 即可发起 UIA 附加。

## 验收

- 从解压后的便携包附加到原生 Win32 夹具，读取命名控件并验证界面中的 UIA 功能。
- 覆盖同进程双窗口、刷新、目标窗口关闭、断开和 Worker 清理。
- 复验资源管理器窗口，并运行已有 WPF 附加和 MCP 回归。
