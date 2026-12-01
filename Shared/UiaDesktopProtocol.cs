namespace Snoop;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.Serialization;

internal static class UiaDesktopProtocol
{
    internal const string Option = "--uia-desktop";
    internal const string HostMissing = "UIA_HOST_MISSING";
    internal const string HostUnavailable = "UIA_HOST_UNAVAILABLE";
    internal const string WorkerMissing = "UIA_WORKER_MISSING";
    internal const string WorkerUnavailable = "UIA_WORKER_UNAVAILABLE";
    internal const string RuntimeUnavailable = "UIA_RUNTIME_UNAVAILABLE";
    internal const string UnsupportedArchitecture = "UIA_ARCHITECTURE_UNSUPPORTED";
    internal const string WindowNotFound = "WINDOW_NOT_FOUND";
    internal const string TargetNotAttached = "TARGET_NOT_ATTACHED";
    internal const string Timeout = "TIMEOUT";
    internal const string ActionOutcomeUnknown = "ACTION_OUTCOME_UNKNOWN";
    internal const int MaximumActionValueLength = 256;

    internal static bool IsAction(string? operation) => operation is "invoke" or "toggle" or "set_value";

    internal static bool IsValidActionState(string? state)
    {
        if (state is not { Length: 64 })
        {
            return false;
        }

        foreach (var character in state)
        {
            if (character is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsRuntimeUnavailableExitCode(int exitCode)
        => exitCode is unchecked((int)0x80008083) or unchecked((int)0x80008096);
}

[DataContract]
internal sealed class UiaDesktopRequest
{
    [DataMember]
    public string? Operation { get; set; }

    [DataMember(EmitDefaultValue = false)]
    public string? ElementId { get; set; }

    [DataMember(EmitDefaultValue = false)]
    public string? Cursor { get; set; }

    [DataMember(EmitDefaultValue = false)]
    public string? Value { get; set; }

    [DataMember(EmitDefaultValue = false)]
    public string? ExpectedActionState { get; set; }
}

[DataContract]
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized by the Snoop launcher.")]
internal sealed class UiaDesktopReply
{
    [DataMember]
    public string? Error { get; set; }

    [DataMember]
    public UiaDesktopElement? Element { get; set; }

    [DataMember]
    public UiaDesktopElement[] Nodes { get; set; } = System.Array.Empty<UiaDesktopElement>();

    [DataMember]
    public string? NextCursor { get; set; }

    [DataMember]
    public bool? ForeignProcessSubtreeSkipped { get; set; }

    [DataMember]
    public bool Terminal { get; set; }

    // True requires a matching Worker receipt. False means the action was rejected before dispatch.
    [DataMember]
    public bool? ActionApplied { get; set; }
}

[DataContract]
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Deserialized by the Snoop launcher.")]
internal sealed class UiaDesktopElement
{
    [DataMember]
    public string ElementId { get; set; } = string.Empty;

    [DataMember]
    public string? ParentId { get; set; }

    [DataMember]
    public int Depth { get; set; }

    [DataMember]
    public string Name { get; set; } = string.Empty;

    [DataMember]
    public string AutomationId { get; set; } = string.Empty;

    [DataMember]
    public string ClassName { get; set; } = string.Empty;

    [DataMember]
    public string ControlType { get; set; } = string.Empty;

    [DataMember]
    public string FrameworkId { get; set; } = string.Empty;

    [DataMember]
    public bool IsEnabled { get; set; }

    [DataMember]
    public bool IsOffscreen { get; set; }

    [DataMember]
    public bool IsPassword { get; set; }

    [DataMember]
    public string[] Patterns { get; set; } = System.Array.Empty<string>();

    [DataMember]
    public string? Value { get; set; }

    [DataMember]
    public bool? IsReadOnly { get; set; }

    [DataMember]
    public string? ToggleState { get; set; }

    [DataMember]
    public bool ValueTruncated { get; set; }

    [DataMember]
    public string? InvokeActionState { get; set; }

    [DataMember]
    public string? SetValueActionState { get; set; }

    [DataMember]
    public string? ToggleActionState { get; set; }
}
