# Snoop Next 便携预览版

## 使用范围

从 [Snoop Next Releases](https://github.com/finisitineris/Snoop-Next/releases) 下载便携 ZIP 和对应的 SHA-256 文件。将两个文件放在同一目录，在 PowerShell 中核对摘要。

```powershell
$zip = Get-Item -LiteralPath (Read-Host '输入下载的 ZIP 路径')
$expected = (Get-Content -LiteralPath ($zip.FullName + '.sha256') -Raw).Trim()
if ((Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash -ne $expected) {
    throw 'ZIP 的 SHA-256 与发布记录不一致。'
}
```

校验通过后，将整包解压至独立目录并打开 `Snoop.exe`。

Launcher 的构建目标为 .NET Framework 4.6.2，已有 CLR4 桌面验收使用 .NET Framework 4.8.1。Windows x64 的打包验收覆盖 CLR4 x86 与 .NET 10 x64 WPF 测试目标，验证 Launcher 附加、断开和认证 MCP Probe。MCP 启动需要与 Windows 原生架构匹配的 ASP.NET Core Runtime 10。使用 UIA 检查器或通过 MCP 操作 UIA 时，还需要匹配架构的 .NET Desktop Runtime 10。便携 ZIP 已包含对应架构的 MCP Host 和 UIA Worker。见[UIA 附加说明](uia-desktop-attach.md)和[兼容性矩阵](p0/SMOKE-MATRIX.md)。

便携启动沿用 Snoop 的设置与日志查找路径，可能访问同一 Windows 用户下的 `%APPDATA%\Snoop`。与上游 Snoop 并行评估时，使用独立 Windows 用户。见[设置路径](../../Snoop.Core/SettingsHelper.cs)。

## 候选资产与验收

1. 选择 `develop` 上成功完成 Windows 构建、包内容检查、WPF 附加、UIA 操作和 MCP 验收的运行。若 `develop` 的最新提交缺少 push 运行，可在 GitHub Actions 的 `continuous` 工作流中选中 `develop` 并手动运行同一套检查。核对并记录该运行的提交和链接。
2. 下载该运行的 `portable-preview` 工件。工作流使用实际通过验收的 ZIP，并核对构建及候选包的 SHA-256。工件包含 `SnoopNext-<版本>-portable.zip` 和同名 `.sha256`。
3. 使用独立 Windows 用户或干净 VM 复验候选 ZIP。在 GitHub Actions 的 `portable-preview-acceptance` 工作流中选中 `develop`，填入 `portable-preview` 工件 ID 和候选 ZIP 的 SHA-256。该运行在新的 Windows VM 上解压原候选 ZIP，并验证 CLR4 x86 与 .NET 10 x64 的 WPF 附加和认证 Probe，以及实际启动器的 UIA 检查和 MCP 审批。记录该运行的链接和结果。
4. 以 ZIP 中的构建版本为发布版本，在 GitHub 创建指向候选提交的预发布草稿。上传 ZIP 与 SHA-256，填写签名状态、运行时、支持范围、使用步骤和验收记录。发布前再次核对标签、提交、版本及资产摘要。

预览版分发使用便携 ZIP。MSI 的安装身份、升级、卸载与签名验收属于安装版的发布准备。
