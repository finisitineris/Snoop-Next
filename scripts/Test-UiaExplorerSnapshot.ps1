#Requires -Version 7.2

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HostPath,
    [Parameter(Mandatory)][string]$WorkerPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::UserInteractive) {
    throw 'Run this smoke test in an interactive Windows desktop session.'
}

$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$workerExecutable = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$explorerExecutable = Join-Path $env:SystemRoot 'explorer.exe'
$culture = [Globalization.CultureInfo]::InvariantCulture

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class SnoopExplorerSnapshotWindow
{
    private delegate bool EnumCallback(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder value, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder value, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);

    public static HashSet<IntPtr> CaptureHandles()
    {
        var handles = new HashSet<IntPtr>();
        if (!EnumWindows((hwnd, _) => { handles.Add(hwnd); return true; }, IntPtr.Zero))
        {
            throw new InvalidOperationException("Could not enumerate top-level window handles.");
        }

        return handles;
    }

    public static int GetMatchingProcessId(IntPtr hwnd, string folderMarker)
    {
        const uint root = 2;
        if (hwnd == IntPtr.Zero || GetAncestor(hwnd, root) != hwnd || !IsWindowVisible(hwnd))
        {
            return 0;
        }

        var value = new StringBuilder(512);
        if (GetClassName(hwnd, value, value.Capacity) == 0 || value.ToString() != "CabinetWClass")
        {
            return 0;
        }

        value.Clear();
        return GetWindowText(hwnd, value, value.Capacity) != 0
            && value.ToString().Contains(folderMarker, StringComparison.Ordinal)
            ? GetProcessId(hwnd) : 0;
    }

    public static int GetProcessId(IntPtr hwnd) =>
        GetWindowThreadProcessId(hwnd, out var processId) == 0 ? 0 : (int)processId;

    public static bool Close(IntPtr hwnd, string folderMarker, int processId)
    {
        const uint close = 0x0010;
        return GetMatchingProcessId(hwnd, folderMarker) == processId
            && PostMessage(hwnd, close, IntPtr.Zero, IntPtr.Zero);
    }
}
'@

function Invoke-ExplorerSnapshot([int]$Depth, [int]$MaxNodes) {
    $info = [Diagnostics.ProcessStartInfo]::new($hostExecutable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in @('--uia-snapshot', $windowHandle, $workerExecutable, [string]$Depth, [string]$MaxNodes)) {
        $info.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000) -or !$stdout.Wait(5000) -or !$stderr.Wait(5000)) {
            throw "Explorer snapshot at depth $Depth did not finish in time."
        }

        $json = $stdout.Result.Trim()
        if (!$json -or ($json -split '\r?\n').Count -ne 1) {
            throw 'The Explorer snapshot did not write exactly one JSON line.'
        }
        try { $reply = ConvertFrom-Json -AsHashtable -InputObject $json }
        catch { throw 'The Explorer snapshot did not return valid JSON.' }

        if ($process.ExitCode -ne 0 -or $reply['schemaVersion'] -cne '1.0' -or
            $reply['ok'] -ne $true -or $null -ne $reply['error']) {
            $errorCode = if ($reply['error'] -is [Collections.IDictionary]) { $reply['error']['code'] }
            throw "Explorer snapshot at depth $Depth failed (exit $($process.ExitCode), code $errorCode)."
        }
        if (![string]::IsNullOrWhiteSpace($stderr.Result)) {
            throw 'The Explorer snapshot wrote unexpected diagnostics.'
        }
        if ($json.Contains($contentsMarker, [StringComparison]::Ordinal)) {
            throw 'The Explorer snapshot exposed the fixture file contents.'
        }

        $data = $reply['data']
        $nodes = @($data['nodes'])
        if ($data['windowHandle'] -cne $windowHandle -or $data['processId'] -ne $owner.Id -or
            $data['processCreationTime'] -cne $processCreationTime -or $data['className'] -cne 'CabinetWClass' -or
            !([string]$data['title']).Contains($folderMarker, [StringComparison]::Ordinal)) {
            throw 'The Explorer snapshot did not match the selected window and process.'
        }
        if ($data['depth'] -ne $Depth -or $nodes.Count -eq 0 -or $nodes.Count -gt $MaxNodes -or
            @($nodes | Where-Object { $_['depth'] -lt 0 -or $_['depth'] -gt $Depth }).Count) {
            throw 'The Explorer snapshot exceeded the requested bounds.'
        }
        return $data
    } finally {
        if (!$process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
        $process.Dispose()
    }
}

$suffix = [Guid]::NewGuid().ToString('N')
$folderMarker = "SnoopExplorerFixture-$suffix"
$fileStem = "SnoopExplorerFile-$suffix"
$fileName = "$fileStem.txt"
$directoryName = "SnoopExplorerDirectory-$suffix"
$contentsMarker = 'SnoopExplorerContents-' + [Guid]::NewGuid().ToString('N')
$contents = [Text.Encoding]::UTF8.GetBytes($contentsMarker)

$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$folder = [IO.Path]::GetFullPath((Join-Path $temp $folderMarker))
if (![string]::Equals([IO.Path]::GetDirectoryName($folder), $temp, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Invalid location for the disposable Explorer folder.'
}
[void](New-Item -ItemType Directory -Path $folder)
$owner = $null
$handle = [IntPtr]::Zero
try {
    $filePath = Join-Path $folder $fileName
    [IO.File]::WriteAllBytes($filePath, $contents)
    [void][IO.Directory]::CreateDirectory((Join-Path $folder $directoryName))

    $existing = [SnoopExplorerSnapshotWindow]::CaptureHandles()
    $start = [Diagnostics.ProcessStartInfo]::new($folder)
    $start.UseShellExecute = $true
    $start.Verb = 'opennewwindow'
    $launcher = [Diagnostics.Process]::Start($start)
    if ($null -ne $launcher) { $launcher.Dispose() }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        foreach ($candidate in [SnoopExplorerSnapshotWindow]::CaptureHandles()) {
            if ($existing.Contains($candidate)) { continue }
            $ownerId = [SnoopExplorerSnapshotWindow]::GetMatchingProcessId($candidate, $folderMarker)
            if (!$ownerId) { continue }

            $candidateOwner = [Diagnostics.Process]::GetProcessById($ownerId)
            try {
                if ($candidateOwner.Path -ine $explorerExecutable) { continue }
                [void]$candidateOwner.SafeHandle
                if ([SnoopExplorerSnapshotWindow]::GetMatchingProcessId($candidate, $folderMarker) -ne $ownerId) { continue }

                $handle = $candidate
                $owner = $candidateOwner
                break
            } finally {
                if ($candidateOwner -ne $owner) { $candidateOwner.Dispose() }
            }
        }
        if ($null -ne $owner) { break }
        Start-Sleep -Milliseconds 100
    } while ($timer.ElapsedMilliseconds -lt 20000)
    if ($null -eq $owner) {
        throw 'Explorer did not open a new window for the disposable fixture folder.'
    }

    $windowHandle = $handle.ToInt64().ToString($culture)
    $processCreationTime = $owner.StartTime.ToUniversalTime().ToFileTimeUtc().ToString($culture)
    $root = Invoke-ExplorerSnapshot -Depth 0 -MaxNodes 1
    if (@($root['nodes']).Count -ne 1 -or $root['truncated']) {
        throw 'The root-only Explorer snapshot did not return exactly the root node.'
    }

    $deep = Invoke-ExplorerSnapshot -Depth 16 -MaxNodes 200
    $entries = @($deep['nodes'] | Where-Object { $_['controlType'] -cin @('ControlType.ListItem', 'ControlType.DataItem') })
    $files = @($entries | Where-Object { $_['name'] -cin @($fileName, $fileStem) })
    $directories = @($entries | Where-Object { $_['name'] -ceq $directoryName })
    if ($files.Count -ne 1 -or $directories.Count -ne 1) {
        throw 'The Explorer snapshot did not return the fixture file and directory.'
    }
    if ($owner.HasExited -or [SnoopExplorerSnapshotWindow]::GetMatchingProcessId($handle, $folderMarker) -ne $owner.Id) {
        throw 'The Explorer fixture window did not survive the snapshot.'
    }
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($filePath)) -cne [Convert]::ToBase64String($contents)) {
        throw 'The Explorer snapshot changed the fixture file contents.'
    }
} finally {
    try {
        if ($null -ne $owner -and !$owner.HasExited -and
            [SnoopExplorerSnapshotWindow]::GetProcessId($handle) -eq $owner.Id) {
            if (![SnoopExplorerSnapshotWindow]::Close($handle, $folderMarker, $owner.Id)) {
                throw 'Could not close the verified Explorer fixture window.'
            }

            $timer = [Diagnostics.Stopwatch]::StartNew()
            while ([SnoopExplorerSnapshotWindow]::GetProcessId($handle) -eq $owner.Id) {
                if ($timer.ElapsedMilliseconds -ge 5000) { throw 'The Explorer fixture window did not close in time.' }
                Start-Sleep -Milliseconds 100
            }
        }
    } finally {
        if ($null -ne $owner) { $owner.Dispose() }
        Remove-Item -LiteralPath $folder -Recurse -Force
    }
}

Write-Host "PASS Explorer deep UIA snapshot found fixture entries in $(@($deep['nodes']).Count) nodes, preserved file contents and left the window open until cleanup"
