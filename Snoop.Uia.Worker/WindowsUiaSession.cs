namespace Snoop;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

internal sealed class WindowsUiaSession : IDisposable
{
    private const int MaxDepth = 8;
    private const int MaxPageSize = 100;
    private const int MaxHandles = 4096;
    private const int MaxCursors = 16;
    private const int MaxAncestors = 128;
    private const int MaxTextLength = 256;
    private const int MaxWindowCount = 16;
    private const uint GaRoot = 2;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x100000;
    private const uint WaitTimeout = 0x102;
    private static readonly TimeSpan PreparationLifetime = TimeSpan.FromSeconds(90);

    private readonly int processId;
    private readonly SafeProcessHandle process;
    private readonly IntPtr selectedWindow;
    private readonly bool allowsActions;
    private readonly bool targetIdentityVerified;
    private readonly Dictionary<string, ElementEntry> handles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ElementEntry> handlesByRuntimeKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TreeCursor> cursors = new(StringComparer.Ordinal);
    private IntPtr window;
    private ElementEntry? root;
    private PreparedAction? preparation;

    public WindowsUiaSession(int processId, long creationTime, IntPtr selectedWindow, bool allowActions)
    {
        this.processId = processId;
        this.selectedWindow = selectedWindow;
        this.allowsActions = allowActions;
        this.process = NativeMethods.OpenProcess(QueryLimitedInformation | Synchronize, false, processId);
        this.targetIdentityVerified = this.VerifyTargetIdentity(creationTime);
    }

    private bool IsWindowScoped => this.selectedWindow != IntPtr.Zero;

    public UiaWorkerReply Handle(UiaWorkerRequest request)
    {
        try
        {
            if (this.process.IsInvalid || NativeMethods.WaitForSingleObject(this.process, 0) != WaitTimeout)
            {
                return new UiaWorkerReply(Error: "TARGET_EXITED");
            }

            if (!this.targetIdentityVerified
                || (!this.allowsActions && request.Operation is not ("discover" or "open" or "tree" or "inspect")))
            {
                return new UiaWorkerReply(Error: "ACCESS_DENIED");
            }

            return request.Operation switch
            {
                "discover" => this.Discover(),
                "open" => this.Open(request.WindowHandle),
                "tree" => this.ReadTree(request),
                "inspect" => this.Inspect(request.ElementId, request.IncludeSupportedPatterns),
                "prepare" => this.Prepare(request),
                "invoke" or "set_value" or "toggle" => this.Apply(request),
                _ => new UiaWorkerReply(Error: "INVALID_ARGUMENT"),
            };
        }
        catch (UiaFailure exception)
        {
            return new UiaWorkerReply(Error: exception.Message);
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            return new UiaWorkerReply(Error: MapProviderFailure(exception));
        }
    }

    public void Dispose()
    {
        this.process.Dispose();
    }

    private bool VerifyTargetIdentity(long creationTime)
    {
        if (this.process.IsInvalid
            || !NativeMethods.ProcessIdToSessionId(Environment.ProcessId, out var ownSession)
            || !NativeMethods.ProcessIdToSessionId(this.processId, out var targetSession)
            || ownSession != targetSession
            || !NativeMethods.GetProcessTimes(this.process, out var created, out _, out _, out _)
            || (((long)created.dwHighDateTime << 32) | (uint)created.dwLowDateTime) != creationTime)
        {
            return false;
        }

        if (this.IsWindowScoped)
        {
            return true;
        }

        var image = new StringBuilder(32768);
        var length = image.Capacity;
        return NativeMethods.QueryFullProcessImageNameW(this.process, 0, image, ref length)
            && string.Equals(Path.GetFileName(image.ToString()), "Snoop.Uia.Fixture.exe", StringComparison.OrdinalIgnoreCase);
    }

    private UiaWorkerReply Discover()
    {
        var windows = new List<UiaWorkerWindow>();
        var title = new StringBuilder(MaxTextLength + 1);
        var className = new StringBuilder(MaxTextLength + 1);
        if (this.IsWindowScoped)
        {
            CollectWindow(this.selectedWindow, IntPtr.Zero);
            return new UiaWorkerReply(Windows: windows.ToArray());
        }

        var enumerated = NativeMethods.EnumDesktopWindows(IntPtr.Zero, CollectWindow, IntPtr.Zero);
        return enumerated
            ? new UiaWorkerReply(Windows: windows.ToArray())
            : new UiaWorkerReply(Error: "PROVIDER_ERROR");

        bool CollectWindow(IntPtr handle, IntPtr parameter)
        {
            if (windows.Count < MaxWindowCount && this.OwnsVisibleWindow(handle)
                && NativeMethods.GetClassNameW(handle, className, className.Capacity) > 0)
            {
                var name = className.ToString();
                if (this.IsWindowScoped || name.StartsWith("WindowsForms10.", StringComparison.Ordinal))
                {
                    // For a different process, GetWindowText reads the caption without sending WM_GETTEXT.
                    var titleLength = NativeMethods.GetWindowTextW(handle, title, title.Capacity);
                    windows.Add(new UiaWorkerWindow(handle.ToInt64(), titleLength == 0 ? string.Empty : Clip(title.ToString()), name));
                }
            }

            return true;
        }
    }

    private UiaWorkerReply Open(long handle)
    {
        if (this.root is not null)
        {
            return new UiaWorkerReply(Error: "INVALID_ARGUMENT");
        }

        var discovered = this.Discover();
        if (discovered.Error is not null)
        {
            return discovered;
        }

        if (discovered.Windows?.Any(candidate => candidate.WindowHandle == handle) != true)
        {
            return new UiaWorkerReply(Error: "WINDOW_NOT_FOUND");
        }

        var targetWindow = new IntPtr(handle);
        var element = AutomationElement.FromHandle(targetWindow);
        if (!this.OwnsVisibleWindow(targetWindow) || element is null || element.Current.ProcessId != this.processId)
        {
            return new UiaWorkerReply(Error: "WINDOW_NOT_FOUND");
        }

        var entry = new ElementEntry(NewId(), element, null, 0);
        var response = Describe(entry, includeValues: false);
        this.window = targetWindow;
        this.root = entry;
        this.handles.Add(entry.Id, entry);
        return new UiaWorkerReply(Element: response);
    }

    private bool OwnsVisibleWindow(IntPtr handle)
        => handle != IntPtr.Zero
           && (!this.IsWindowScoped || (handle == this.selectedWindow && NativeMethods.GetAncestor(handle, GaRoot) == handle))
           && NativeMethods.GetWindowThreadProcessId(handle, out var owner) != 0
           && owner == this.processId
           && NativeMethods.IsWindowVisible(handle);

    private ElementEntry Resolve(string? elementId)
    {
        if (this.root is not { } attachedRoot || !this.OwnsVisibleWindow(this.window)
            || elementId is null || !this.handles.TryGetValue(elementId, out var entry)
            || !this.IsWithin(entry.Element, attachedRoot.Element))
        {
            throw new UiaFailure("STALE_HANDLE");
        }

        return entry;
    }

    private bool IsWithin(AutomationElement element, AutomationElement scope)
    {
        AutomationElement? current = element;
        for (var depth = 0; current is not null && depth <= MaxAncestors; depth++)
        {
            if (current.Current.ProcessId != this.processId)
            {
                return false;
            }

            if (current == scope)
            {
                return true;
            }

            current = TreeWalker.ControlViewWalker.GetParent(current);
        }

        return false;
    }

    private UiaWorkerReply Inspect(string? elementId, bool includeSupportedPatterns)
    {
        var entry = this.Resolve(elementId);
        var snapshot = Describe(entry, includeValues: this.allowsActions,
            includeSupportedPatterns: this.IsWindowScoped && includeSupportedPatterns);
        if (this.IsWindowScoped)
        {
            this.Resolve(entry.Id);
        }

        return new UiaWorkerReply(Element: snapshot);
    }

    private UiaWorkerReply ReadTree(UiaWorkerRequest request)
    {
        var maximumDepth = this.IsWindowScoped ? UiaWorkerLimits.ReadOnlyTreeDepth : MaxDepth;
        if (request.Depth < 0 || request.Depth > maximumDepth || request.PageSize is < 1 or > MaxPageSize)
        {
            return new UiaWorkerReply(Error: "INVALID_ARGUMENT");
        }

        var entry = this.Resolve(request.ElementId ?? this.root?.Id);
        TreePosition? position = new(entry.Element, null, 0, entry.Id);
        if (request.Cursor is { } cursorId)
        {
            if (!this.cursors.TryGetValue(cursorId, out var cursor)
                || cursor.RootId != entry.Id || cursor.Depth != request.Depth || cursor.PageSize != request.PageSize)
            {
                return new UiaWorkerReply(Error: "INVALID_CURSOR");
            }

            position = cursor.Position;
            if (!this.IsCurrentPosition(position, entry.Element))
            {
                this.cursors.Remove(cursorId);
                return new UiaWorkerReply(Error: "STALE_HANDLE");
            }
        }

        var page = new List<UiaWorkerElement>(request.PageSize);
        var newHandles = new List<ElementEntry>(request.PageSize);
        var retiredHandles = new HashSet<string>(StringComparer.Ordinal);
        var scopedPositions = this.IsWindowScoped ? new List<TreePosition>(request.PageSize) : null;
        var foreignProcessSubtreeSkipped = false;
        while (position is not null && page.Count < request.PageSize)
        {
            if (scopedPositions is not null && !this.IsCurrentPosition(position, entry.Element))
            {
                return new UiaWorkerReply(Error: "STALE_HANDLE");
            }

            if (position.Id is null)
            {
                var runtimeKey = GetRuntimeKey(position.Element);
                var existing = runtimeKey is null ? null : this.handlesByRuntimeKey.GetValueOrDefault(runtimeKey);
                if (existing is not null && !retiredHandles.Contains(existing.Id) && this.CanReuseHandle(existing, entry.Element))
                {
                    position = position with { Id = existing.Id };
                }
                else
                {
                    if (existing is not null)
                    {
                        retiredHandles.Add(existing.Id);
                    }

                    if (this.handles.Count - retiredHandles.Count + newHandles.Count >= MaxHandles)
                    {
                        return new UiaWorkerReply(Error: "RESOURCE_LIMIT");
                    }

                    position = position with { Id = NewId() };
                    newHandles.Add(new ElementEntry(position.Id!, position.Element, position.Parent?.Id, position.Depth, runtimeKey));
                }
            }

            page.Add(Describe(new ElementEntry(position.Id!, position.Element, position.Parent?.Id, position.Depth), includeValues: false));
            scopedPositions?.Add(position);
            position = this.NextPosition(position, request.Depth, ref foreignProcessSubtreeSkipped);
        }

        if (scopedPositions is not null)
        {
            // External providers can reparent controls while the Worker is collecting metadata.
            this.Resolve(entry.Id);
            if (scopedPositions.Any(candidate => !this.IsCurrentPosition(candidate, entry.Element)))
            {
                return new UiaWorkerReply(Error: "STALE_HANDLE");
            }
        }

        // Commit only after the whole page is available.
        foreach (var retiredHandle in retiredHandles)
        {
            this.handles.Remove(retiredHandle);
        }

        foreach (var newHandle in newHandles)
        {
            this.handles.Add(newHandle.Id, newHandle);
            if (newHandle.RuntimeKey is { } runtimeKey)
            {
                this.handlesByRuntimeKey[runtimeKey] = newHandle;
            }
        }

        if (request.Cursor is not null)
        {
            this.cursors.Remove(request.Cursor);
        }

        string? nextCursor = null;
        if (position is not null)
        {
            if (this.cursors.Count >= MaxCursors)
            {
                this.cursors.Remove(this.cursors.Keys.First());
            }

            nextCursor = NewId();
            this.cursors.Add(nextCursor, new TreeCursor(entry.Id, request.Depth, request.PageSize, position));
        }

        return new UiaWorkerReply(Nodes: page.ToArray(), NextCursor: nextCursor,
            ForeignProcessSubtreeSkipped: this.IsWindowScoped ? foreignProcessSubtreeSkipped : null);
    }

    private static string? GetRuntimeKey(AutomationElement element)
        => element.GetRuntimeId() is { Length: > 0 } id
            ? Convert.ToHexString(MemoryMarshal.AsBytes(id.AsSpan()))
            : null;

    private bool CanReuseHandle(ElementEntry entry, AutomationElement scope)
    {
        try
        {
            // A runtime ID can be recycled. Keep the original node only while it is still live in this scope.
            return this.IsWithin(entry.Element, scope);
        }
        catch (Exception exception) when (IsProviderFailure(exception) && MapProviderFailure(exception) == "STALE_HANDLE")
        {
            return false;
        }
    }

    private bool IsCurrentPosition(TreePosition position, AutomationElement scope)
    {
        while (position.Parent is { } parent)
        {
            if (position.Element.Current.ProcessId != this.processId
                || TreeWalker.ControlViewWalker.GetParent(position.Element) != parent.Element)
            {
                return false;
            }

            position = parent;
        }

        return position.Element == scope;
    }

    private TreePosition? NextPosition(TreePosition position, int depth, ref bool foreignProcessSubtreeSkipped)
    {
        var walker = TreeWalker.ControlViewWalker;
        if (position.Depth < depth && this.FindOwnedSibling(walker.GetFirstChild(position.Element), ref foreignProcessSubtreeSkipped) is { } child)
        {
            return new TreePosition(child, position, position.Depth + 1);
        }

        for (TreePosition? current = position; current?.Parent is { } parent; current = parent)
        {
            if (this.FindOwnedSibling(walker.GetNextSibling(current.Element), ref foreignProcessSubtreeSkipped) is { } sibling)
            {
                return new TreePosition(sibling, parent, current.Depth);
            }
        }

        return null;
    }

    private AutomationElement? FindOwnedSibling(AutomationElement? candidate, ref bool foreignProcessSubtreeSkipped)
    {
        var skipped = 0;
        while (candidate is not null)
        {
            var candidateProcessId = candidate.Current.ProcessId;
            if (candidateProcessId == this.processId)
            {
                return candidate;
            }

            foreignProcessSubtreeSkipped |= candidateProcessId > 0;
            if (++skipped == MaxAncestors)
            {
                throw new UiaFailure("RESOURCE_LIMIT");
            }

            candidate = TreeWalker.ControlViewWalker.GetNextSibling(candidate);
        }

        return null;
    }

    private UiaWorkerReply Prepare(UiaWorkerRequest request)
    {
        this.preparation = null;
        var target = this.Resolve(request.ElementId);
        var action = CaptureAction(target, request.Action, request.Value);
        if (request.ExpectedActionState is { } expected
            && !string.Equals(expected, GetActionState(target.Id, request.Action!, action.Fingerprint, action.RuntimeId), StringComparison.Ordinal))
        {
            return new UiaWorkerReply(Error: "TARGET_CHANGED");
        }

        if (this.IsWindowScoped)
        {
            this.Resolve(target.Id);
        }

        var token = NewId();
        this.preparation = new PreparedAction(token, request.Action!, target.Id, request.Value, action.Fingerprint, action.RuntimeId, Stopwatch.GetTimestamp());
        return new UiaWorkerReply(Element: action.Preview, PreparationToken: token);
    }

    private UiaWorkerReply Apply(UiaWorkerRequest request)
    {
        if (this.preparation is not { } prepared || request.PreparationToken != prepared.Token)
        {
            return new UiaWorkerReply(Error: "TARGET_CHANGED");
        }

        this.preparation = null;
        if (request.Operation != prepared.Action || request.ElementId != prepared.ElementId || request.Value != prepared.Value
            || Stopwatch.GetElapsedTime(prepared.Created) >= PreparationLifetime)
        {
            return new UiaWorkerReply(Error: "TARGET_CHANGED");
        }

        var target = this.Resolve(request.ElementId);
        var action = CaptureAction(target, request.Operation, request.Value);
        if (action.Fingerprint != prepared.Fingerprint || !action.RuntimeId.AsSpan().SequenceEqual(prepared.RuntimeId))
        {
            return new UiaWorkerReply(Error: "TARGET_CHANGED");
        }

        if (this.IsWindowScoped)
        {
            this.Resolve(target.Id);
        }

        try
        {
            action.Apply();
            return new UiaWorkerReply(AppliedPreparationToken: prepared.Token);
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            // A provider can throw after dispatch. The host must never replay a write on this result.
            return new UiaWorkerReply(Error: "OUTCOME_UNKNOWN");
        }
    }

    private static ActionCandidate CaptureAction(ElementEntry target, string? action, string? value)
    {
        if (action is not ("invoke" or "set_value" or "toggle")
            || (action == "set_value"
                ? value is null or { Length: > MaxTextLength } || value.Contains('\0', StringComparison.Ordinal)
                : value is not null))
        {
            throw new UiaFailure("INVALID_ARGUMENT");
        }

        var element = target.Element;
        var current = element.Current;
        if (!current.IsEnabled)
        {
            throw new UiaFailure("ELEMENT_NOT_ENABLED");
        }

        if (current.IsPassword)
        {
            throw new UiaFailure("ACCESS_DENIED");
        }

        var controlType = current.ControlType?.ProgrammaticName ?? throw new UiaFailure("UNSUPPORTED");
        var fingerprint = new ActionFingerprint(current.Name, current.AutomationId, current.ClassName,
            controlType, current.NativeWindowHandle, null, null);
        var preview = Describe(target, includeValues: false) with
        {
            Name = Clip(fingerprint.Name),
            AutomationId = Clip(fingerprint.AutomationId),
            ClassName = Clip(fingerprint.ClassName),
            ControlType = Clip(fingerprint.ControlType),
        };
        if (!preview.IsEnabled || preview.IsPassword)
        {
            throw new UiaFailure("TARGET_CHANGED");
        }

        var runtimeId = element.GetRuntimeId();

        switch (action)
        {
            case "invoke" when TryPattern<InvokePattern>(element, InvokePattern.Pattern) is { } invoke:
                return new ActionCandidate(preview, fingerprint, runtimeId, invoke.Invoke);
            case "toggle" when TryPattern<TogglePattern>(element, TogglePattern.Pattern) is { } toggle:
                var state = toggle.Current.ToggleState.ToString();
                return new ActionCandidate(preview with { ToggleState = state }, fingerprint with { ToggleState = state },
                    runtimeId, toggle.Toggle);
            case "set_value" when TryPattern<ValuePattern>(element, ValuePattern.Pattern) is { } setValue:
                if (setValue.Current.IsReadOnly)
                {
                    throw new UiaFailure("ACCESS_DENIED");
                }

                var before = setValue.Current.Value;
                return new ActionCandidate(preview with
                {
                    Value = Clip(before),
                    IsReadOnly = false,
                    ValueTruncated = before.Length > MaxTextLength,
                }, fingerprint with { ValueHash = HashValue(before) }, runtimeId, () => setValue.SetValue(value!));
            default:
                throw new UiaFailure("UNSUPPORTED");
        }
    }

    private static UiaWorkerElement Describe(ElementEntry entry, bool includeValues, bool includeSupportedPatterns = false)
    {
        var element = entry.Element;
        var current = element.Current;
        var patterns = new List<string>(3);
        ValuePattern? value = null;
        TogglePattern? toggle = null;
        if (includeSupportedPatterns)
        {
            // Full pattern discovery queries the provider for each recognized pattern.
            patterns.AddRange(element.GetSupportedPatterns().Select(pattern => Automation.PatternName(pattern) ?? pattern.ProgrammaticName));
        }
        else
        {
            if (TryPattern<InvokePattern>(element, InvokePattern.Pattern) is not null)
            {
                patterns.Add("Invoke");
            }

            value = TryPattern<ValuePattern>(element, ValuePattern.Pattern);
            if (value is not null)
            {
                patterns.Add("Value");
            }

            toggle = TryPattern<TogglePattern>(element, TogglePattern.Pattern);
            if (toggle is not null)
            {
                patterns.Add("Toggle");
            }
        }

        var password = current.IsPassword;
        (string? Text, bool? IsReadOnly) valueData = default;
        if (includeValues && !password)
        {
            try
            {
                if ((includeSupportedPatterns ? TryPattern<ValuePattern>(element, ValuePattern.Pattern) : value) is { } valuePattern)
                {
                    var state = valuePattern.Current;
                    valueData = (state.Value, state.IsReadOnly);
                }
            }
            catch (Exception exception) when (IsProviderFailure(exception))
            {
                // A provider can report support while failing to return optional action metadata.
            }
        }

        string? toggleState = null;
        if (includeValues)
        {
            try
            {
                var togglePattern = includeSupportedPatterns ? TryPattern<TogglePattern>(element, TogglePattern.Pattern) : toggle;
                toggleState = togglePattern?.Current.ToggleState.ToString();
            }
            catch (Exception exception) when (IsProviderFailure(exception))
            {
                // Keep the remaining inspection metadata available.
            }
        }

        var (currentValue, isReadOnly) = valueData;
        var name = current.Name;
        var automationId = current.AutomationId;
        var className = current.ClassName;
        var controlType = current.ControlType?.ProgrammaticName;
        var snapshot = new UiaWorkerElement(entry.Id, entry.ParentId, entry.Depth, Clip(name), Clip(automationId),
            Clip(className), Clip(controlType), Clip(current.FrameworkId), current.IsEnabled, current.IsOffscreen, password,
            patterns.ToArray(), currentValue is null ? null : Clip(currentValue), isReadOnly, toggleState,
            ValueTruncated: currentValue?.Length > MaxTextLength);
        if (!includeValues || !includeSupportedPatterns || !snapshot.IsEnabled || password || controlType is null)
        {
            return snapshot;
        }

        var canInvoke = patterns.Contains("Invoke", StringComparer.Ordinal);
        var canSetValue = currentValue is not null && isReadOnly == false;
        if (!canInvoke && !canSetValue && toggleState is null)
        {
            return snapshot;
        }

        try
        {
            var fingerprint = new ActionFingerprint(name, automationId, className, controlType, current.NativeWindowHandle, null, null);
            var runtimeId = element.GetRuntimeId();
            return snapshot with
            {
                InvokeActionState = canInvoke ? GetActionState(entry.Id, "invoke", fingerprint, runtimeId) : null,
                SetValueActionState = canSetValue
                    ? GetActionState(entry.Id, "set_value", fingerprint with { ValueHash = HashValue(currentValue!) }, runtimeId) : null,
                ToggleActionState = toggleState is not null
                    ? GetActionState(entry.Id, "toggle", fingerprint with { ToggleState = toggleState }, runtimeId) : null,
            };
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            return snapshot;
        }
    }

    private static string HashValue(string value) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(value.AsSpan())));

    private static string GetActionState(string elementId, string action, ActionFingerprint fingerprint, int[] runtimeId)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendText(elementId);
        AppendText(action);
        AppendText(fingerprint.Name);
        AppendText(fingerprint.AutomationId);
        AppendText(fingerprint.ClassName);
        AppendText(fingerprint.ControlType);
        AppendText(fingerprint.ValueHash);
        AppendText(fingerprint.ToggleState);
        Span<int> nativeIdentity = stackalloc int[] { fingerprint.WindowHandle, runtimeId.Length };
        hash.AppendData(MemoryMarshal.AsBytes(nativeIdentity));
        hash.AppendData(MemoryMarshal.AsBytes(runtimeId.AsSpan()));
        return Convert.ToHexString(hash.GetHashAndReset());

        void AppendText(string? value)
        {
            Span<int> length = stackalloc int[] { value?.Length ?? -1 };
            hash.AppendData(MemoryMarshal.AsBytes(length));
            if (value is not null)
            {
                hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
            }
        }
    }

    private static TPattern? TryPattern<TPattern>(AutomationElement element, AutomationPattern pattern)
        where TPattern : class
        => element.TryGetCurrentPattern(pattern, out var result) ? result as TPattern : null;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Clip(string? value)
    {
        if (value is null || value.Length <= MaxTextLength)
        {
            return value ?? string.Empty;
        }

        var length = char.IsHighSurrogate(value[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return value[..length];
    }

    private static bool IsProviderFailure(Exception exception)
        => exception is ElementNotAvailableException or ElementNotEnabledException or COMException or InvalidOperationException
            or ArgumentException or TimeoutException or UnauthorizedAccessException or NotSupportedException;

    private static string MapProviderFailure(Exception exception) => exception switch
    {
        ElementNotAvailableException or COMException { HResult: unchecked((int)0x80040201) } => "STALE_HANDLE",
        ElementNotEnabledException or COMException { HResult: unchecked((int)0x80040200) } => "ELEMENT_NOT_ENABLED",
        TimeoutException or COMException { HResult: unchecked((int)0x80131505) } => "TIMEOUT",
        NotSupportedException or COMException { HResult: unchecked((int)0x80040204) } => "UNSUPPORTED",
        UnauthorizedAccessException or COMException { HResult: unchecked((int)0x80070005) } => "ACCESS_DENIED",
        _ => "PROVIDER_ERROR",
    };

    private sealed record ElementEntry(string Id, AutomationElement Element, string? ParentId, int Depth, string? RuntimeKey = null);

    private sealed record TreePosition(AutomationElement Element, TreePosition? Parent, int Depth, string? Id = null);

    private sealed record TreeCursor(string RootId, int Depth, int PageSize, TreePosition Position);

    private sealed record ActionFingerprint(
        string Name, string AutomationId, string ClassName, string ControlType, int WindowHandle, string? ValueHash, string? ToggleState);

    private sealed record ActionCandidate(UiaWorkerElement Preview, ActionFingerprint Fingerprint, int[] RuntimeId, Action Apply);

    private sealed record PreparedAction(
        string Token, string Action, string ElementId, string? Value, ActionFingerprint Fingerprint, int[] RuntimeId, long Created);

    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Private worker result code requires a specific failure code.")]
    private sealed class UiaFailure : Exception
    {
        public UiaFailure(string code)
            : base(code)
        {
        }
    }

    private static class NativeMethods
    {
        [return: MarshalAs(UnmanagedType.Bool)]
        public delegate bool WindowCallback(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr window, StringBuilder text, int capacity);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr window, StringBuilder className, int capacity);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ProcessIdToSessionId(int processId, out uint sessionId);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeProcessHandle process, out FILETIME creationTime, out FILETIME exitTime, out FILETIME kernelTime, out FILETIME userTime);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    }
}
