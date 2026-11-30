namespace Snoop.Bridge.Contracts;

public static class BridgeErrorCodes
{
    public const string InvalidValue = "INVALID_VALUE";
    public const string NotSupported = "NOT_SUPPORTED";
    public const string TargetNotAttached = "TARGET_NOT_ATTACHED";
    public const string StaleHandle = "STALE_HANDLE";
    public const string Timeout = "TIMEOUT";
    public const string Cancelled = "CANCELLED";
    public const string TargetExited = "TARGET_EXITED";
    public const string RateLimited = "RATE_LIMITED";
    public const string InspectorError = "INSPECTOR_ERROR";
    public const string ReadOnlyProperty = "READ_ONLY_PROPERTY";
    public const string TargetChanged = "TARGET_CHANGED";
}
