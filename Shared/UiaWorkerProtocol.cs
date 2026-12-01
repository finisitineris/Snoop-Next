namespace Snoop;

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

internal static class UiaWorkerLimits
{
    public const int ReadOnlyTreeDepth = 16;
}

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Constructed by the host and deserialized in the UIA worker.")]
internal sealed record UiaWorkerRequest(
    string Operation,
    long WindowHandle = 0,
    string? ElementId = null,
    int Depth = 1,
    int PageSize = 50,
    string? Cursor = null,
    string? Value = null,
    string? Action = null,
    string? PreparationToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncludeSupportedPatterns = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedActionState = null);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Constructed by the UIA worker and deserialized in the host.")]
internal sealed record UiaWorkerReply(
    string? Error = null,
    UiaWorkerWindow[]? Windows = null,
    UiaWorkerElement? Element = null,
    UiaWorkerElement[]? Nodes = null,
    string? NextCursor = null,
    string? PreparationToken = null,
    string? AppliedPreparationToken = null,
    bool? ForeignProcessSubtreeSkipped = null);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Constructed by the UIA worker and deserialized in the host.")]
internal sealed record UiaWorkerWindow(long WindowHandle, string Title, string ClassName);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Constructed by the UIA worker and deserialized in the host.")]
internal sealed record UiaWorkerElement(
    string ElementId,
    string? ParentId,
    int Depth,
    string Name,
    string AutomationId,
    string ClassName,
    string ControlType,
    string FrameworkId,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsPassword,
    string[] Patterns,
    string? Value = null,
    bool? IsReadOnly = null,
    string? ToggleState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ValueTruncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InvokeActionState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SetValueActionState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToggleActionState = null);
