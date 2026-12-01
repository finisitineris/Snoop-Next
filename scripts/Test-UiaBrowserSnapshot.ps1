#Requires -Version 7.2

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$HostPath,
    [Parameter(Mandatory)][string]$WorkerPath,
    [Parameter(Mandatory)][string]$BrowserPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::UserInteractive) {
    throw 'Run this smoke test in an interactive Windows desktop session.'
}

$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$workerExecutable = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$browserExecutable = (Get-Item -LiteralPath $BrowserPath).FullName
$browserName = [IO.Path]::GetFileName($browserExecutable)
$policyPath = switch ($browserName) {
    'chrome.exe' { 'SOFTWARE\Policies\Google\Chrome' }
    'msedge.exe' { 'SOFTWARE\Policies\Microsoft\Edge' }
    default { throw 'BrowserPath must point to chrome.exe or msedge.exe.' }
}
foreach ($hive in @([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryHive]::LocalMachine)) {
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32)) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
        $key = $null
        try {
            $key = $base.OpenSubKey($policyPath)
            if ($null -ne $key -and $key.GetValueNames() -contains 'UserDataDir') {
                throw 'The browser is managed by a UserDataDir policy. A disposable browser profile cannot be guaranteed.'
            }
        } finally {
            if ($null -ne $key) { $key.Dispose() }
            $base.Dispose()
        }
    }
}

function Invoke-WindowSnapshot([int]$Depth) {
    $info = [Diagnostics.ProcessStartInfo]::new($hostExecutable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in @('--uia-snapshot', $windowHandle, $workerExecutable, [string]$Depth, '200')) {
        $info.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000) -or !$stdout.Wait(5000) -or !$stderr.Wait(5000)) {
            throw "Snapshot at depth $Depth did not finish in time."
        }
        $json = $stdout.Result.Trim()
        if (![string]::IsNullOrWhiteSpace($stderr.Result) -or ($json -split '\r?\n').Count -ne 1) {
            throw 'The snapshot did not write exactly one JSON line with no diagnostics.'
        }
        try { $reply = ConvertFrom-Json -AsHashtable $json }
        catch { throw 'The snapshot did not return valid JSON.' }
        if ($process.ExitCode -ne 0 -or $reply['schemaVersion'] -cne '1.0' -or $reply['ok'] -ne $true -or $null -ne $reply['error']) {
            $errorCode = if ($reply['error'] -is [Collections.IDictionary]) { $reply['error']['code'] }
            throw "Snapshot at depth $Depth failed (exit $($process.ExitCode), code $errorCode)."
        }
        if ($json.Contains($inputValue, [StringComparison]::Ordinal)) {
            throw 'The snapshot exposed the fixture input value.'
        }
        $data = $reply['data']
        $nodes = @($data['nodes'])
        if ($data['windowHandle'] -cne $windowHandle -or $data['processId'] -ne $browser.Id -or
            $data['processCreationTime'] -cne $processCreationTime -or
            !$data['title'].StartsWith($title, [StringComparison]::Ordinal)) {
            throw 'The snapshot did not match the selected browser window and process.'
        }
        if ($data['depth'] -ne $Depth -or $nodes.Count -eq 0 -or $nodes.Count -gt 200 -or
            @($nodes | Where-Object { $_['depth'] -lt 0 -or $_['depth'] -gt $Depth }).Count) {
            throw 'The snapshot did not match the requested bounds.'
        }
        return $data
    } finally {
        if (!$process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
        $process.Dispose()
    }
}

$suffix = [Guid]::NewGuid().ToString('N')
$title = "SnoopBrowserFixture-$suffix"
$heading = "SnoopBrowserHeading-$suffix"
$button = "SnoopBrowserButton-$suffix"
$inputLabel = "SnoopBrowserInput-$suffix"
$inputValue = "SnoopFixtureValue-$suffix"
$page = "<!doctype html><meta charset=utf-8><title>$title</title><h1>$heading</h1><input aria-label=$inputLabel value=$inputValue><button>$button</button>"
$pageBase64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($page))

$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$profile = [IO.Path]::GetFullPath((Join-Path $temp "snoop-uia-browser-$suffix"))
if (![string]::Equals([IO.Path]::GetDirectoryName($profile), $temp, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Invalid location for the disposable browser profile.'
}
[void](New-Item -ItemType Directory -Path $profile)
$browser = $null
try {
    $info = [Diagnostics.ProcessStartInfo]::new($browserExecutable)
    $info.UseShellExecute = $false
    # Keep the fixture renderer HWND attached when another window covers the browser.
    foreach ($argument in @("--user-data-dir=$profile", '--disable-background-networking', '--disable-backgrounding-occluded-windows', '--disable-component-update',
        '--disable-sync', '--no-default-browser-check', '--no-first-run', '--disable-features=msEdgeFirstRunExperience,msEdgeSignIn',
        '--enable-features=UiaProvider', '--force-renderer-accessibility=complete', '--new-window', "data:text/html;base64,$pageBase64")) {
        $info.ArgumentList.Add($argument)
    }
    $browser = [Diagnostics.Process]::Start($info)
    [void]$browser.SafeHandle

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $browser.Refresh()
        if ($browser.HasExited) { throw "The fixture browser exited before it displayed the page (exit $($browser.ExitCode))." }
        $handle = $browser.MainWindowHandle
        $windowTitle = $browser.MainWindowTitle
        if ($handle -ne [IntPtr]::Zero -and $windowTitle.StartsWith($title, [StringComparison]::Ordinal) -and
            [IO.File]::Exists((Join-Path $profile 'Local State'))) { break }
        Start-Sleep -Milliseconds 100
    } while ($timer.ElapsedMilliseconds -lt 25000)
    if ($timer.ElapsedMilliseconds -ge 25000) { throw 'The browser did not open the fixture page using its disposable profile.' }
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $windowHandle = $handle.ToInt64().ToString($culture)
    $processCreationTime = $browser.StartTime.ToUniversalTime().ToFileTimeUtc().ToString($culture)

    [void](Invoke-WindowSnapshot 6)
    $deep = Invoke-WindowSnapshot 16
    $document = @($deep['nodes'] | Where-Object { $_['name'] -ceq $title -and $_['controlType'] -ceq 'ControlType.Document' })
    if ($document.Count -ne 1) { throw 'The deep snapshot did not return exactly one fixture document.' }
    $descendants = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    [void]$descendants.Add($document[0]['elementId'])
    $fixtureNodes = foreach ($node in $deep['nodes']) {
        if ($descendants.Contains($node['parentId'])) {
            [void]$descendants.Add($node['elementId'])
            $node
        }
    }
    if (@($fixtureNodes | Where-Object { $_['name'] -ceq $heading }).Count -lt 1 -or
        @($fixtureNodes | Where-Object { $_['name'] -ceq $button -and $_['controlType'] -ceq 'ControlType.Button' }).Count -ne 1 -or
        @($fixtureNodes | Where-Object { $_['name'] -ceq $inputLabel -and $_['controlType'] -ceq 'ControlType.Edit' }).Count -ne 1) {
        throw 'The deep snapshot did not return the fixture heading, button and input below the document.'
    }
    if ($browser.HasExited) { throw 'The snapshot closed the browser fixture.' }
} finally {
    try {
        if ($null -ne $browser -and !$browser.HasExited) {
            $browser.Kill($true)
            if (!$browser.WaitForExit(5000)) { throw 'The fixture browser did not exit.' }
        }
    } finally {
        if ($null -ne $browser) { $browser.Dispose() }
        for ($attempt = 0; $attempt -lt 4; $attempt++) {
            try {
                Remove-Item -LiteralPath $profile -Recurse -Force
                break
            } catch {
                if ($attempt -eq 3) { throw }
                Start-Sleep -Milliseconds 250
            }
        }
    }
}

$browserVersion = (Get-Item -LiteralPath $browserExecutable).VersionInfo.ProductVersion
Write-Host "PASS $browserName $browserVersion deep UIA snapshot found fixture content, omitted input values, and preserved the browser until cleanup"
