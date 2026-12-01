#Requires -Version 7.2

[CmdletBinding(DefaultParameterSetName = 'Default')]
param(
    [Parameter(Mandatory)][string]$HostPath,
    [Parameter(Mandatory)][string]$FixturePath,
    [Parameter(Mandatory)][string]$WorkerPath,
    [Parameter(ParameterSetName = 'InvalidReceipt')][switch]$ExpectInvalidActionReceipt,
    [Parameter(ParameterSetName = 'CrashCleanup')][switch]$TestHostCrashCleanup,
    [Parameter(ParameterSetName = 'ReadOnlyWindow')][switch]$TestReadOnlyWindow,
    [Parameter(ParameterSetName = 'WritableWindow')][switch]$TestWritableWindow,
    [Parameter(ParameterSetName = 'WindowSnapshot')][switch]$TestWindowSnapshot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::UserInteractive) {
    throw 'Run this smoke test in an interactive Windows desktop session.'
}

function Assert-Condition([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Read-ControlLine {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.ElapsedMilliseconds -lt 10000) {
        $pending = $hostProcess.StandardOutput.ReadLineAsync()
        if (-not $pending.Wait([Math]::Max(1, 10000 - [int]$timer.ElapsedMilliseconds))) { break }
        if ($null -eq $pending.Result) { break }
        if (-not $pending.Result.StartsWith("AUDIT2`t", [StringComparison]::Ordinal)) { return $pending.Result }
    }
    throw 'MCP Host did not send the expected control frame.'
}

function Send-ControlLine([string]$Line) {
    $hostProcess.StandardInput.WriteLine($Line)
    $hostProcess.StandardInput.Flush()
}

function Assert-ControlReply([string]$Command, [string]$Expected) {
    Send-ControlLine $Command
    Assert-Condition ((Read-ControlLine) -ceq $Expected) "Expected MCP control response '$Expected'."
}

function New-PairedClient {
    $id = [Guid]::NewGuid().ToString('N')
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
    Assert-ControlReply "ADD1`t$id`t$token" "CLIENT1`t$id`tAdded"
    return @{ id = $id; token = $token }
}

function Invoke-UiRequest {
    param(
        [string]$Method,
        [string]$Name,
        [hashtable]$Arguments = @{},
        $Client = $primary,
        [int]$ExpectedStatus = 200,
        [scriptblock]$OnPrompt
    )

    # Space requests to stay below the Host's loopback rate limit.
    Start-Sleep -Milliseconds 80
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "http://127.0.0.1:$port/mcp")
    try {
        if ($null -ne $Client) {
            $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Client.token)
        }
        $request.Headers.Accept.ParseAdd('application/json, text/event-stream')
        $request.Headers.Add('MCP-Protocol-Version', '2026-07-28')
        $request.Headers.Add('Mcp-Method', $Method)
        $parameters = @{
            _meta = @{
                'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
                'io.modelcontextprotocol/clientInfo' = @{ name = 'Snoop.Uia.Smoke'; version = '1.0' }
                'io.modelcontextprotocol/clientCapabilities' = @{}
            }
        }
        if ($Name) {
            $request.Headers.Add('Mcp-Name', $Name)
            $parameters.name = $Name
            $parameters.arguments = $Arguments
        }
        $payload = @{
            jsonrpc = '2.0'
            id = 1
            method = $Method
            params = $parameters
        } | ConvertTo-Json -Compress -Depth 8
        $request.Content = [Net.Http.StringContent]::new($payload, [Text.Encoding]::UTF8, 'application/json')
        $pending = $http.SendAsync($request)
        if ($OnPrompt) { & $OnPrompt }
        $response = $pending.GetAwaiter().GetResult()
        try {
            Assert-Condition ([int]$response.StatusCode -eq $ExpectedStatus) "$Method $Name returned HTTP $([int]$response.StatusCode). Expected $ExpectedStatus."
            if ($ExpectedStatus -ne 200) { return }
            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if ($response.Content.Headers.ContentType.MediaType -eq 'text/event-stream') {
                $body = ($body -split '\r?\n' | Where-Object { $_.StartsWith('data:') } |
                    ForEach-Object { $_.Substring(5).TrimStart() } |
                    Where-Object { ($_ | ConvertFrom-Json -AsHashtable)['id'] -eq 1 } | Select-Object -First 1)
            }
            $reply = ConvertFrom-Json -AsHashtable $body
            Assert-Condition ($reply['jsonrpc'] -ceq '2.0' -and $reply['id'] -eq 1 -and !$reply['error']) "$Method $Name failed at JSON-RPC level."
            return $reply['result']
        } finally {
            $response.Dispose()
        }
    } finally {
        $request.Dispose()
    }
}

function Invoke-UiTool {
    param(
        [string]$Name,
        [hashtable]$Arguments = @{},
        $Client = $primary,
        [string]$ExpectedError,
        [scriptblock]$OnPrompt
    )

    $result = (Invoke-UiRequest -Method 'tools/call' -Name $Name -Arguments $Arguments -Client $Client -OnPrompt $OnPrompt)['structuredContent']
    Assert-Condition ($null -ne $result -and $result['schemaVersion'] -ceq '1.0') "$Name omitted the MCP envelope."
    if ($ExpectedError) {
        $actual = if ($result['ok']) { 'success' } else { $result['error']['code'] }
        Assert-Condition (!$result['ok'] -and $actual -ceq $ExpectedError) "$Name returned $actual. Expected $ExpectedError."
        return
    }
    if (!$result['ok']) { throw "$Name returned $($result['error']['code']): $($result['error']['message'])" }
    return $result['data']
}

function Wait-FixtureFile([string]$Name, [scriptblock]$Accept, [string]$Directory = $stateDirectory) {
    $path = Join-Path $Directory $Name
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
            $file = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
            try {
                $reader = [IO.StreamReader]::new($file)
                try { $state = ConvertFrom-Json -AsHashtable $reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $file.Dispose() }
            if (& $Accept $state) { return $state }
        }
        Start-Sleep -Milliseconds 50
    } while ($timer.Elapsed.TotalSeconds -lt 10)
    throw "The fixture did not publish the expected $Name state."
}

function Start-IndependentFixture([string]$Directory, [string]$SnapshotMarker, [switch]$IncludeSibling) {
    [void][IO.Directory]::CreateDirectory($Directory)
    $info = [Diagnostics.ProcessStartInfo]::new($fixtureExecutable)
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($argument in @('--ready-file', (Join-Path $Directory 'ready.json'), '--state-file', (Join-Path $Directory 'state.json'))) {
        $info.ArgumentList.Add($argument)
    }
    if ($SnapshotMarker) {
        $info.ArgumentList.Add('--snapshot-marker')
        $info.ArgumentList.Add($SnapshotMarker)
    }
    if ($IncludeSibling) { $info.ArgumentList.Add('--sibling-window') }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.StandardInput.WriteLine('START1')
        $process.StandardInput.Flush()
        if (!$IncludeSibling) { $process.StandardInput.Close() }
        $fixtureReady = Wait-FixtureFile 'ready.json' { param($state) $state.processId -gt 0 -and $state.windowHandle -ne 0 } $Directory
        Assert-Condition (!$process.HasExited -and $fixtureReady.processId -eq $process.Id) 'Fixture ready file did not identify the process started by this test.'
        return @{ process = $process; ready = $fixtureReady }
    } catch {
        try {
            if (!$process.HasExited) { $process.Kill(); [void]$process.WaitForExit(5000) }
        } finally { $process.Dispose() }
        throw
    }
}

function Assert-WritableStartupRejected([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($hostExecutable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $rejected = [Diagnostics.Process]::Start($info)
    try {
        $rejected.StandardInput.WriteLine('CONTROL1')
        $rejected.StandardInput.Close()
        $status = $rejected.StandardOutput.ReadToEndAsync()
        Assert-Condition ($rejected.WaitForExit(5000) -and $rejected.ExitCode -eq 1 -and $status.Wait(2000) -and
            $status.Result.Trim() -ceq 'START_FAILED') 'The Host accepted a mismatched selected-window startup identity.'
    } finally {
        if (!$rejected.HasExited) { $rejected.Kill($true); [void]$rejected.WaitForExit(5000) }
        $rejected.Dispose()
    }
}

function Invoke-WindowSnapshot([string[]]$Arguments, [int]$ExpectedExitCode = 0, [string]$ExcludedMarker) {
    $info = [Diagnostics.ProcessStartInfo]::new($hostExecutable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.ArgumentList.Add('--uia-snapshot')
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        Assert-Condition ($process.WaitForExit(30000) -and $stdout.Wait(5000) -and $stderr.Wait(5000)) 'Window snapshot did not finish in time.'
        Assert-Condition ($process.ExitCode -eq $ExpectedExitCode) (
            "Window snapshot exited with code $($process.ExitCode), expected $ExpectedExitCode. stdout: $($stdout.Result) stderr: $($stderr.Result)")
        $json = $stdout.Result.Trim()
        Assert-Condition ([string]::IsNullOrWhiteSpace($stderr.Result) -and ($json -split '\r?\n').Count -eq 1) 'Window snapshot did not write exactly one JSON line and no diagnostic output.'
        Assert-Condition (!$ExcludedMarker -or !$json.Contains($ExcludedMarker, [StringComparison]::Ordinal)) 'Window snapshot exposed the excluded provider marker.'
        $reply = ConvertFrom-Json -AsHashtable $json
        Assert-Condition ($null -ne $reply -and $reply['schemaVersion'] -ceq '1.0') 'Window snapshot did not return the versioned JSON envelope.'
        return $reply
    } finally {
        if (!$process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
        $process.Dispose()
    }
}

function Assert-MixedProcessWindowSnapshot([hashtable]$Selected, [hashtable]$Unselected, [int]$OwnedNodeCount) {
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $windowHandle = ([long]$Selected.ready.windowHandle).ToString($culture)
    $selectedId = $Selected.process.Id
    $created = $Selected.process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString($culture)
    $directory = Join-Path $stateDirectory 'hosted-button'
    [void][IO.Directory]::CreateDirectory($directory)
    $marker = 'ForeignScopeButton-' + [Guid]::NewGuid().ToString('N')
    $info = [Diagnostics.ProcessStartInfo]::new($fixtureExecutable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($argument in @('--hosted-button', (Join-Path $directory 'ready.json'), $windowHandle, $selectedId.ToString($culture), $marker)) {
        $info.ArgumentList.Add($argument)
    }
    $foreign = [Diagnostics.Process]::Start($info)
    try {
        [void]$foreign.SafeHandle
        $foreign.StandardInput.WriteLine('START1')
        $foreign.StandardInput.Close()
        $ready = Wait-FixtureFile 'ready.json' { param($state) $state.processId -gt 0 -and $state.windowHandle -ne 0 } $directory
        Assert-Condition (!$foreign.HasExited -and $ready.processId -eq $foreign.Id -and $foreign.Id -ne $selectedId) 'Foreign fixture did not publish its own window.'

        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        $element = [Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$Selected.ready.windowHandle)
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $marker)
        $hosted = $element.FindFirst([Windows.Automation.TreeScope]::Descendants, $name)
        Assert-Condition ($null -ne $hosted -and $hosted.Current.ProcessId -eq $foreign.Id -and
            [long]$hosted.Current.NativeWindowHandle -eq $ready.windowHandle) 'UIA did not expose the foreign fixture control under its test parent.'
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        Assert-Condition ($walker.GetParent($hosted) -eq $element) 'The foreign fixture was not a direct Control View child.'
        $isFirstChild = $walker.GetFirstChild($element) -eq $hosted

        $mixed = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '2', '200') -ExcludedMarker $marker
        $data = $mixed['data']
        Assert-Condition ($mixed['ok'] -eq $true -and $data['windowHandle'] -ceq $windowHandle -and
            $data['processId'] -eq $selectedId -and $data['processCreationTime'] -ceq $created -and
            $data['title'] -ceq $Selected.ready.title) 'Mixed-process snapshot selected the wrong fixture window.'
        Assert-Condition ($data['foreignProcessSubtreeSkipped'] -is [bool] -and $data['foreignProcessSubtreeSkipped'] -and
            $data['truncated'] -eq $false -and @($data['nodes']).Count -eq $OwnedNodeCount) 'Mixed-process snapshot did not report the excluded subtree and preserve all owned nodes.'
        $root = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '0', '1') -ExcludedMarker $marker
        Assert-Condition ($root['ok'] -eq $true -and $root['data']['foreignProcessSubtreeSkipped'] -is [bool] -and
            !$root['data']['foreignProcessSubtreeSkipped'] -and $root['data']['truncated'] -eq $false) 'Root-only snapshot incorrectly reported an unvisited subtree.'
        $capped = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '2', '1') -ExcludedMarker $marker
        Assert-Condition ($capped['ok'] -eq $true -and $capped['data']['truncated'] -eq $true -and
            $capped['data']['foreignProcessSubtreeSkipped'] -is [bool] -and
            (!$isFirstChild -or $capped['data']['foreignProcessSubtreeSkipped'])) 'Snapshot node budget and observed subtree flags did not match traversal.'
        Assert-Condition (!$Selected.process.HasExited -and !$Unselected.process.HasExited -and !$foreign.HasExited) 'The snapshot shut down an independent fixture.'
    } finally {
        try {
            if (!$foreign.HasExited) {
                $foreign.Kill()
                Assert-Condition ($foreign.WaitForExit(5000)) 'The hosted button fixture did not shut down.'
            }
        } finally { $foreign.Dispose() }
    }

    $after = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '2', '200') -ExcludedMarker $marker
    Assert-Condition ($after['ok'] -eq $true -and $after['data']['foreignProcessSubtreeSkipped'] -is [bool] -and
        !$after['data']['foreignProcessSubtreeSkipped'] -and $after['data']['truncated'] -eq $false) 'Snapshot reported a foreign subtree after the fixture exited.'
    Write-Host 'PASS local window snapshot reports observed foreign subtrees without exposing metadata or exceeding its node budget'
}

function Assert-WindowSnapshot([hashtable]$Selected, [hashtable]$Unselected) {
    Assert-Condition ($Selected.ready.title -ceq 'Snoop-Next UIA WinForms Fixture (Selected)' -and
        $Unselected.ready.title -ceq 'Snoop-Next UIA WinForms Fixture (Unselected)') 'Snapshot fixtures did not advertise distinct titles.'
    $invariant = [Globalization.CultureInfo]::InvariantCulture
    $windowHandle = ([long]$Selected.ready.windowHandle).ToString($invariant)
    $created = $Selected.process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString($invariant)
    $reply = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable)
    Assert-Condition ($reply['ok'] -eq $true -and $null -eq $reply['error']) 'Default snapshot did not succeed.'
    $data = $reply['data']
    Assert-Condition ($data['windowHandle'] -ceq $windowHandle -and $data['processId'] -eq $Selected.process.Id -and
        $data['processCreationTime'] -ceq $created -and $data['title'] -ceq $Selected.ready.title -and
        $data['className'] -clike 'WindowsForms10.*') 'Snapshot did not identify the exact selected fixture window and process instance.'
    $nodes = @($data['nodes'])
    Assert-Condition ($data['depth'] -eq 2 -and $data['truncated'] -eq $false -and $nodes.Count -gt 51 -and $nodes.Count -le 200 -and
        $nodes[0]['name'] -ceq $Selected.ready.title) 'Default snapshot did not return the complete selected window tree across multiple pages.'
    Assert-Condition ($data['foreignProcessSubtreeSkipped'] -is [bool] -and !$data['foreignProcessSubtreeSkipped']) 'The single-process fixture did not report a false foreign-subtree flag.'
    $depths = [Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
    for ($index = 0; $index -lt $nodes.Count; $index++) {
        $node = $nodes[$index]
        $parentId = $node['parentId']
        $nodeDepth = $node['depth']
        Assert-Condition ($null -ne $nodeDepth -and $nodeDepth -ge 0 -and $nodeDepth -le $data['depth']) 'Snapshot node depth exceeded the requested bounds.'
        if ($index -eq 0) {
            Assert-Condition ($null -eq $parentId -and $nodeDepth -eq 0) 'Snapshot did not start with a root node.'
        } else {
            Assert-Condition ($parentId -and $depths.ContainsKey($parentId) -and $nodeDepth -eq ($depths[$parentId] + 1)) 'Snapshot omitted a parent, returned it after its child, or assigned the child an incorrect depth.'
        }
        Assert-Condition ($node['elementId'] -and $depths.TryAdd($node['elementId'], $nodeDepth)) 'Snapshot omitted a node ID or returned it more than once.'
        Assert-Condition ($null -eq $node['value'] -and $null -eq $node['toggleState']) 'Read-only snapshot exposed live control state.'
    }
    $valueNodes = @($nodes | Where-Object { $_['name'] -ceq 'Snoop UIA Value' })
    Assert-Condition ($valueNodes.Count -eq 1 -and $valueNodes[0]['patterns'] -ccontains 'Value') 'Snapshot did not preserve the read-only Value pattern metadata.'

    $capped = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '2', '1')
    Assert-Condition ($capped['ok'] -eq $true -and $capped['data']['depth'] -eq 2 -and
        @($capped['data']['nodes']).Count -eq 1 -and $capped['data']['truncated'] -eq $true) 'Snapshot did not mark a node-limited tree as truncated.'
    $paged = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '2', '51')
    Assert-Condition ($paged['ok'] -eq $true -and $paged['data']['depth'] -eq 2 -and
        @($paged['data']['nodes']).Count -eq 51 -and $paged['data']['truncated'] -eq $true) 'Snapshot did not enforce the node limit on the next page.'
    $root = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '0', '1')
    Assert-Condition ($root['ok'] -eq $true -and $root['data']['depth'] -eq 0 -and
        @($root['data']['nodes']).Count -eq 1 -and $root['data']['truncated'] -eq $false) 'A complete root-only snapshot was incorrectly marked as truncated.'
    $deep = Invoke-WindowSnapshot -Arguments @($windowHandle, $workerExecutable, '16', '200')
    Assert-Condition ($deep['ok'] -eq $true -and $deep['data']['depth'] -eq 16 -and
        @($deep['data']['nodes']).Count -ge $nodes.Count) 'Snapshot did not accept the maximum read-only depth.'

    $invalidArguments = @(
        @{ operands = @('0', $workerExecutable); reason = 'zero window handle' }
        @{ operands = @($windowHandle, $workerExecutable, '17'); reason = 'out-of-range depth' }
        @{ operands = @($windowHandle, $workerExecutable, '2', '201'); reason = 'out-of-range node limit' }
        @{ operands = @($windowHandle, (Join-Path $stateDirectory 'missing/Snoop.Uia.Worker.exe')); reason = 'missing Worker executable' }
    )
    foreach ($invalid in $invalidArguments) {
        $failure = Invoke-WindowSnapshot -Arguments $invalid.operands -ExpectedExitCode 2
        Assert-Condition ($failure['ok'] -eq $false -and $null -eq $failure['data'] -and $failure['error']['code'] -ceq 'INVALID_VALUE') `
            "Snapshot did not return INVALID_VALUE for $($invalid.reason) without exposing partial data."
    }

    $invalidWorkerDirectory = Join-Path $stateDirectory 'invalid-worker'
    [void][IO.Directory]::CreateDirectory($invalidWorkerDirectory)
    $invalidWorker = Join-Path $invalidWorkerDirectory 'Snoop.Uia.Worker.exe'
    [IO.File]::WriteAllText($invalidWorker, 'Invalid executable for the window snapshot smoke test.')
    $failure = Invoke-WindowSnapshot -Arguments @($windowHandle, $invalidWorker) -ExpectedExitCode 1
    Assert-Condition ($failure['ok'] -eq $false -and $null -eq $failure['data'] -and
        $failure['error']['code'] -ceq 'INSPECTOR_ERROR') 'Snapshot did not return INSPECTOR_ERROR for a Worker that failed to start without exposing partial data.'

    Assert-Condition (!$Selected.process.HasExited -and !$Unselected.process.HasExited) 'The snapshot process shut down an independent fixture.'
    $unchanged = { param($state) $state.invokeCount -eq 0 -and $state.value -ceq 'initial' -and !$state.toggleState }
    [void](Wait-FixtureFile 'state.json' $unchanged)
    [void](Wait-FixtureFile 'state.json' $unchanged (Join-Path $stateDirectory 'unselected'))
    Assert-MixedProcessWindowSnapshot $Selected $Unselected $nodes.Count
    Write-Host 'PASS local window snapshot selects the exact fixture, preserves tree order across pages, enforces limits and reports failures'
}

function Request-UiAttach([string]$Decision, [string]$ExpectedError) {
    Invoke-UiTool request_uia_attach $target -ExpectedError $ExpectedError -OnPrompt {
        $fields = (Read-ControlLine) -csplit '\t'
        Assert-Condition ($fields.Count -eq 6 -and $fields[0] -ceq 'UIA_ATTACH_PROMPT1' -and $fields[1] -cmatch '^[0-9a-f]{32}$' -and
            $fields[2] -ceq $primary.id -and $fields[3] -ceq [string]$target.processId -and
            $fields[4] -ceq $target.processCreationTime -and $fields[5] -ceq $target.windowHandle) `
            'Attach approval was not scoped to the exact client and fixture window.'
        Send-ControlLine "ATTACH_RESULT1`t$($fields[1])`t$Decision"
    }
}

function New-ActionArguments($Node, [string]$Action, [string]$Value) {
    $arguments = @{
        attachmentId = $attachmentId
        elementHandle = $Node.elementHandle
        action = $Action
        requestId = [Guid]::NewGuid().ToString('N')
    }
    if ($Action -ceq 'set_value') { $arguments.value = $Value }
    return $arguments
}

function Send-UiAction([hashtable]$Arguments, [string]$Decision, [string]$ExpectedError, [scriptblock]$BeforeDecision, [scriptblock]$CheckPreview) {
    Invoke-UiTool invoke_uia_element $Arguments -ExpectedError $ExpectedError -OnPrompt {
        $fields = (Read-ControlLine) -csplit '\t'
        Assert-Condition ($fields.Count -eq 10 -and $fields[0] -ceq 'UIA_ACTION_PROMPT1' -and $fields[1] -cmatch '^[0-9a-f]{32}$' -and
            $fields[2] -ceq $primary.id -and $fields[3] -ceq ([Guid]$attachmentId).ToString('N') -and
            $fields[4] -ceq [string]$target.processId -and $fields[5] -ceq $target.processCreationTime -and
            $fields[6] -ceq $target.windowHandle -and $fields[7] -ceq $Arguments.elementHandle -and
            $fields[8] -ceq $Arguments.action) 'Write approval omitted the exact action, client, target window, or element.'
        $preview = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($fields[9])) | ConvertFrom-Json -AsHashtable
        if ($Arguments.action -ceq 'set_value') {
            Assert-Condition ($preview['proposedValue'] -ceq $Arguments.value) 'Value approval did not preview the exact requested text.'
        }
        if ($CheckPreview) { & $CheckPreview $preview }
        if ($BeforeDecision) { & $BeforeDecision }
        Send-ControlLine "WRITE_RESULT1`t$($fields[1])`t$Decision"
    }
}

function Assert-PrototypeShutdown {
    $hostProcess.StandardInput.Close()
    $output = $hostProcess.StandardOutput.ReadToEndAsync()
    Assert-Condition ($hostProcess.WaitForExit(10000) -and $hostProcess.ExitCode -eq 0 -and $output.Wait(2000)) 'MCP Host did not exit cleanly.'
    if ($TestReadOnlyWindow -or $TestWritableWindow) {
        Assert-Condition ($workerProcess.WaitForExit(5000)) 'The Worker survived selected-window MCP Host shutdown.'
        Assert-Condition (!$fixtureProcess.HasExited -and !$unselectedProcess.HasExited) 'Selected-window MCP Host shut down an independent fixture.'
        Write-Host 'PASS selected-window Host releases its Worker and leaves both independent fixtures running'
    } else {
        Assert-Condition ($fixtureProcess.WaitForExit(5000)) 'The owned fixture survived MCP Host shutdown.'
        Write-Host 'PASS prototype Host and fixture shutdown'
    }
}

function Test-OwnedChild([Diagnostics.Process]$Process, [string]$Executable) {
    try {
        [void]$Process.SafeHandle
        if ($Process.HasExited -or $Process.Path -ne $Executable) { return $false }
        $parent = $Process.Parent
        try {
            return $null -ne $parent -and $parent.Id -eq $hostProcess.Id
        } finally {
            if ($null -ne $parent) { $parent.Dispose() }
        }
    } catch [InvalidOperationException], [ComponentModel.Win32Exception] {
        return $false
    }
}

function Get-SessionWorker {
    $workerName = [IO.Path]::GetFileNameWithoutExtension($workerExecutable)
    $workers = @(foreach ($candidate in Get-Process -Name $workerName -ErrorAction SilentlyContinue) {
        if (Test-OwnedChild $candidate $workerExecutable) { $candidate } else { $candidate.Dispose() }
    })
    if ($workers.Count -ne 1) {
        foreach ($candidate in $workers) { $candidate.Dispose() }
        throw 'Expected exactly one UIA Worker from the attached Host.'
    }
    return $workers[0]
}

$stateDirectory = Join-Path ([IO.Path]::GetTempPath()) ('snoop-uia-' + [Guid]::NewGuid().ToString('N'))
$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$fixtureExecutable = (Resolve-Path -LiteralPath $FixturePath).ProviderPath
$workerExecutable = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$hostProcess = [Diagnostics.Process]::new()
$fixtureProcess = $null
$unselectedProcess = $null
$workerProcess = $null
$hostStarted = $false
$http = $null
try {
    [void][IO.Directory]::CreateDirectory($stateDirectory)
    if ($TestReadOnlyWindow -or $TestWritableWindow -or $TestWindowSnapshot) {
        $selected = Start-IndependentFixture $stateDirectory $(if ($TestWindowSnapshot) { 'Selected' }) -IncludeSibling:$TestWritableWindow
        $fixtureProcess = $selected.process
        $ready = $selected.ready
        $unselected = Start-IndependentFixture (Join-Path $stateDirectory 'unselected') $(if ($TestWindowSnapshot) { 'Unselected' })
        $unselectedProcess = $unselected.process
    }
    if ($TestWindowSnapshot) {
        Assert-WindowSnapshot $selected $unselected
        return
    }

    $http = [Net.Http.HttpClient]::new()
    $http.Timeout = [TimeSpan]::FromSeconds(18)
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $port = $listener.LocalEndpoint.Port
    } finally { $listener.Stop() }

    $hostProcess.StartInfo.FileName = $hostExecutable
    if ($TestWritableWindow) {
        $creationTime = $fixtureProcess.StartTime.ToUniversalTime().ToFileTimeUtc().ToString([Globalization.CultureInfo]::InvariantCulture)
        $hostArguments = @([string]$port, '--uia-window', [string]$ready.windowHandle, [string]$fixtureProcess.Id, $creationTime, $workerExecutable)
        $wrongOwner = $hostArguments.Clone()
        $wrongOwner[3] = [string]$unselectedProcess.Id
        Assert-WritableStartupRejected $wrongOwner
        $wrongStart = $hostArguments.Clone()
        $wrongStart[4] = ([long]$creationTime + 1L).ToString([Globalization.CultureInfo]::InvariantCulture)
        Assert-WritableStartupRejected $wrongStart
    } elseif ($TestReadOnlyWindow) {
        $hostArguments = @([string]$port, '--uia-readonly', [string]$ready.windowHandle, $workerExecutable)
    } else {
        $hostArguments = @([string]$port, '--uia-fixture', $fixtureExecutable, $workerExecutable, $stateDirectory)
    }
    foreach ($argument in $hostArguments) {
        $hostProcess.StartInfo.ArgumentList.Add($argument)
    }
    $hostProcess.StartInfo.UseShellExecute = $false
    $hostProcess.StartInfo.CreateNoWindow = $true
    $hostProcess.StartInfo.RedirectStandardInput = $true
    $hostProcess.StartInfo.RedirectStandardOutput = $true
    $hostStarted = $hostProcess.Start()
    Assert-Condition $hostStarted 'MCP Host could not be started.'
    try { Send-ControlLine 'CONTROL1' } catch [IO.IOException] {
        # A Host that rejects its command line may close stdin before reporting START_FAILED.
        if (!$hostProcess.WaitForExit(5000)) { throw }
    }
    $startup = Read-ControlLine
    Assert-Condition ($startup -ceq 'READY') "MCP Host did not start in the requested UIA mode. Received '$startup'."
    $primary = New-PairedClient
    $secondary = New-PairedClient

    if ($TestReadOnlyWindow -or $TestWritableWindow) {
        Invoke-UiRequest -Method 'tools/list' -Client $null -ExpectedStatus 401
        $catalog = (Invoke-UiRequest -Method 'tools/list')['tools']
        $selectedTools = @('list_uia_windows', 'request_uia_attach', 'get_automation_tree', 'inspect_uia_element')
        if ($TestWritableWindow) { $selectedTools += 'invoke_uia_element' }
        $unexpectedTools = Compare-Object $selectedTools @($catalog | ForEach-Object { $_['name'] }) -CaseSensitive
        Assert-Condition ($catalog.Count -eq $selectedTools.Count -and !$unexpectedTools) 'The Host did not expose exactly the selected-window tool catalog.'
        Invoke-UiTool list_processes -ExpectedError 'INVALID_VALUE'
    } else {
        $ready = Wait-FixtureFile 'ready.json' { param($state) $state.processId -gt 0 -and $state.windowHandle -gt 0 }
        $fixtureCandidate = [Diagnostics.Process]::GetProcessById($ready.processId)
        if (!(Test-OwnedChild $fixtureCandidate $fixtureExecutable)) {
            $fixtureCandidate.Dispose()
            throw 'Fixture startup did not identify a live child of the Host.'
        }
        $fixtureProcess = $fixtureCandidate
    }
    $windows = Invoke-UiTool list_uia_windows
    Assert-Condition ($windows.backend -ceq 'uia' -and @($windows.windows).Count -eq 1) 'Discovery must list exactly one fixture window.'
    $window = $windows.windows[0]
    Assert-Condition ($window.processId -eq $ready.processId -and $window.windowHandle -ceq [string]$ready.windowHandle -and
        $window.title -ceq $ready.title -and $window.className -clike 'WindowsForms10.*') 'Discovery did not return the owned WinForms window.'
    $target = @{ processId = $window.processId; processCreationTime = $window.processCreationTime; windowHandle = $window.windowHandle }
    if ($TestReadOnlyWindow -or $TestWritableWindow) {
        $otherTarget = @{
            processId = $unselected.ready.processId
            processCreationTime = $unselectedProcess.StartTime.ToUniversalTime().ToFileTimeUtc().ToString([Globalization.CultureInfo]::InvariantCulture)
            windowHandle = [string]$unselected.ready.windowHandle
        }
        Invoke-UiTool request_uia_attach $otherTarget -ExpectedError 'TARGET_NOT_ATTACHED'
    }
    if ($TestWritableWindow) {
        $sibling = Wait-FixtureFile 'ready.json.sibling' { param($state) $state.windowHandle -ne 0 }
        $siblingTarget = $target.Clone()
        $siblingTarget.windowHandle = [string]$sibling.windowHandle
        Invoke-UiTool request_uia_attach $siblingTarget -ExpectedError 'WINDOW_NOT_FOUND'
    }
    $wrongProcess = $target.Clone()
    $wrongProcess.processId = $PID
    Invoke-UiTool request_uia_attach $wrongProcess -ExpectedError 'TARGET_NOT_ATTACHED'
    $wrongCreationTime = $target.Clone()
    $wrongCreationTime.processCreationTime = ([long]$target.processCreationTime + 1L).ToString([Globalization.CultureInfo]::InvariantCulture)
    Invoke-UiTool request_uia_attach $wrongCreationTime -ExpectedError 'TARGET_NOT_ATTACHED'
    $forged = $target.Clone()
    $forged.windowHandle = '1'
    Invoke-UiTool request_uia_attach $forged -ExpectedError 'WINDOW_NOT_FOUND'
    Request-UiAttach 'Denied' 'PERMISSION_DENIED'
    $session = Request-UiAttach 'Approved'
    $attachmentId = $session.attachmentId
    Assert-Condition ($session.backend -ceq 'uia' -and $session.root -and $attachmentId) 'Approved attach did not return a live UIA root.'
    if ($TestReadOnlyWindow) {
        $readCapabilities = @('get_automation_tree', 'inspect_uia_element')
        Assert-Condition ($session.capabilities.Count -eq $readCapabilities.Count -and
            !(Compare-Object $readCapabilities @($session.capabilities) -CaseSensitive)) 'Read-only attachment exposed an unexpected capability.'
        Invoke-UiTool get_automation_tree @{ attachmentId = $attachmentId; depth = 7; pageSize = 4 } -ExpectedError 'INVALID_VALUE'
    } elseif ($TestWritableWindow) {
        Assert-Condition ($session.capabilities -ccontains 'invoke_uia_element') 'Writable attachment omitted its action capability.'
    }

    if ($TestHostCrashCleanup) {
        $workerProcess = Get-SessionWorker
        Assert-Condition (!$fixtureProcess.HasExited) 'The fixture exited before the Host crash test.'

        # Terminate only the Host so that the test observes system cleanup of both live children.
        $hostProcess.Kill()
        Assert-Condition ($hostProcess.WaitForExit(5000)) 'The Host did not exit after being terminated.'
        $cleanup = [Diagnostics.Stopwatch]::StartNew()
        $workerExited = $workerProcess.WaitForExit(5000)
        $fixtureExited = $fixtureProcess.WaitForExit([Math]::Max(0, 5000 - [int]$cleanup.ElapsedMilliseconds))
        Assert-Condition ($workerExited -and $fixtureExited) "Host crash cleanup did not finish. Worker exited: $workerExited. Fixture exited: $fixtureExited."
        Write-Host 'PASS Host crash exited the owned WinForms fixture and attached UIA Worker'
        return
    }

    $tree = @{ attachmentId = $attachmentId; depth = 2; pageSize = 4 }
    Invoke-UiTool get_automation_tree $tree -Client $secondary -ExpectedError 'TARGET_NOT_ATTACHED'
    if (!$TestReadOnlyWindow -and !$TestWritableWindow) { Invoke-UiTool get_visual_tree $tree -ExpectedError 'TARGET_NOT_ATTACHED' }
    $names = @{}
    $handles = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $pages = 0
    do {
        $page = Invoke-UiTool get_automation_tree $tree
        $pages++
        Assert-Condition ($pages -le 20 -and @($page.nodes).Count -le $tree.pageSize) 'Tree pagination exceeded its bounds.'
        foreach ($node in $page.nodes) {
            Assert-Condition ($handles.Add($node.elementHandle)) 'The tree returned a duplicate element handle.'
            if ($node.name) { $names[$node.name] = $node }
        }
        $tree.cursor = $page.nextCursor
    } while ($tree.cursor)
    Assert-Condition ($pages -gt 1 -and @($names.Keys -like 'Page item *').Count -eq 12 -and $handles.Contains($session.root)) `
        'Paginated traversal did not return the fixture root and all of its page items.'
    $invoke = $names['Snoop UIA Invoke']
    $value = $names['Snoop UIA Value']
    $toggle = $names['Snoop UIA Toggle']
    $remove = $names['Snoop UIA Remove']
    $stale = $names['Snoop UIA Stale']
    Assert-Condition ($null -ne $invoke -and $null -ne $value -and $null -ne $toggle -and $null -ne $remove -and $null -ne $stale) `
        'The automation tree omitted one or more fixture controls.'
    if (!$ExpectInvalidActionReceipt) {
        $refresh = Invoke-UiTool get_automation_tree @{ attachmentId = $attachmentId; depth = 2; pageSize = 50 }
        $refreshedInvoke = @($refresh.nodes | Where-Object name -CEQ $invoke.name)
        Assert-Condition ($refreshedInvoke.Count -eq 1 -and $refreshedInvoke[0].elementHandle -ceq $invoke.elementHandle) `
            'Refreshing an unchanged UIA tree allocated a new handle for the existing control.'
    }
    Assert-Condition ($invoke.patterns -ccontains 'Invoke' -and $value.patterns -ccontains 'Value' -and
        $toggle.patterns -ccontains 'Toggle') 'UIA did not report Invoke, Value and Toggle on their respective fixture controls.'
    $valueIdentity = @{ attachmentId = $attachmentId; elementHandle = $value.elementHandle }
    $valueInfo = Invoke-UiTool inspect_uia_element $valueIdentity
    if ($TestReadOnlyWindow) {
        Assert-Condition ($valueInfo.name -ceq $value.name -and $valueInfo.isEnabled -and
            $valueInfo.patterns -ccontains 'Value' -and $null -eq $valueInfo['value']) `
            'Read-only element inspection did not preserve metadata while withholding the control value.'
        $mode = [Guid]::NewGuid().ToString('N')
        Assert-ControlReply "WRITE_MODE1`t$mode`t1" "CLIENT1`t$mode`tReadOnly"
        Invoke-UiTool invoke_uia_element (New-ActionArguments $invoke 'invoke') -ExpectedError 'PERMISSION_DENIED'
        [void](Wait-FixtureFile 'state.json' { param($state) $state.invokeCount -eq 0 -and $state.value -ceq 'initial' })
        Write-Host 'PASS read-only Host exposes only the approved window and rejects actions while preserving inspection metadata'
        $workerProcess = Get-SessionWorker
        Assert-PrototypeShutdown
        return
    }
    Assert-Condition ($valueInfo.name -ceq $value.name -and $valueInfo.isEnabled -and $valueInfo.value -ceq 'initial' -and
        $valueInfo.isReadOnly -eq $false) 'Element inspection failed to return the editable fixture value and properties.'
    Write-Host 'PASS owned WinForms discovery, consent, scoped attachment, tree pagination, properties and patterns'

    $invokeArguments = New-ActionArguments $invoke 'invoke'
    Invoke-UiTool invoke_uia_element $invokeArguments -ExpectedError 'PERMISSION_DENIED'
    $mode = [Guid]::NewGuid().ToString('N')
    Assert-ControlReply "WRITE_MODE1`t$mode`t1" "CLIENT1`t$mode`tWriteRequestsAllowed"
    if ($TestWritableWindow) {
        Assert-Condition ($null -eq $names['Snoop UIA sibling button'] -and $null -eq $value['value'] -and $null -eq $toggle['toggleState']) `
            'The selected-window tree exposed a sibling or live control state.'
        $password = $names['Snoop UIA Password']
        Assert-Condition ($null -ne $password) 'The selected-window tree omitted the password fixture control.'
        $passwordInfo = Invoke-UiTool inspect_uia_element @{ attachmentId = $attachmentId; elementHandle = $password.elementHandle }
        Assert-Condition ($passwordInfo.isPassword -and $null -eq $passwordInfo['value'] -and $null -eq $passwordInfo['isReadOnly'] -and
            !(($passwordInfo | ConvertTo-Json -Compress).Contains('fixture-secret', [StringComparison]::Ordinal))) 'Password inspection exposed fixture data.'
        Invoke-UiTool invoke_uia_element (New-ActionArguments $password 'set_value' 'ignored') -ExpectedError 'ACCESS_DENIED'
        Send-UiAction (New-ActionArguments $value 'set_value' 'denied') 'Denied' 'PERMISSION_DENIED'
        [void](Wait-FixtureFile 'state.json' { param($state) $state.value -ceq 'initial' })
    }
    Invoke-UiTool invoke_uia_element $invokeArguments -Client $secondary -ExpectedError 'TARGET_NOT_ATTACHED'
    Send-UiAction (New-ActionArguments $invoke 'invoke') 'Denied' 'PERMISSION_DENIED'
    Send-UiAction (New-ActionArguments $invoke 'invoke') 'ApprovedSession' 'PERMISSION_DENIED'
    $approvedInvoke = New-ActionArguments $invoke 'invoke'
    $expectedInvokeError = if ($ExpectInvalidActionReceipt) { 'ACTION_OUTCOME_UNKNOWN' }
    $action = Send-UiAction $approvedInvoke 'ApprovedOnce' -ExpectedError $expectedInvokeError -BeforeDecision {
        Invoke-UiTool inspect_uia_element $valueIdentity -ExpectedError 'RATE_LIMITED'
        [void](Wait-FixtureFile 'state.json' { param($state) $state.invokeCount -eq 0 })
    }
    [void](Wait-FixtureFile 'state.json' { param($state) $state.invokeCount -eq 1 })
    $conflict = $approvedInvoke.Clone()
    $conflict.elementHandle = $remove.elementHandle
    if ($ExpectInvalidActionReceipt) {
        Invoke-UiTool invoke_uia_element $approvedInvoke -ExpectedError 'ACTION_OUTCOME_UNKNOWN'
        Invoke-UiTool invoke_uia_element $conflict -ExpectedError 'INVALID_VALUE'
        Invoke-UiTool inspect_uia_element $valueIdentity -ExpectedError 'TARGET_NOT_ATTACHED'
        $state = Wait-FixtureFile 'state.json' { param($current) $current.invokeCount -eq 1 -and !$current.staleRemoved }
        Assert-Condition ($state.value -ceq 'initial') 'The unknown-outcome replay changed fixture state.'
        Write-Host 'PASS invalid Worker receipt preserves unknown outcome, retires the Worker and prevents duplicate dispatch'
        Assert-PrototypeShutdown
        return
    }

    Assert-Condition ($action.dispatched -and $action.action -ceq 'invoke') 'Approved Invoke was not dispatched.'
    $replay = Invoke-UiTool invoke_uia_element $approvedInvoke
    Assert-Condition ($replay.dispatched -and $replay.action -ceq 'invoke') 'Exact replay did not return the original action result.'
    Invoke-UiTool invoke_uia_element $conflict -ExpectedError 'INVALID_VALUE'

    $valueArguments = New-ActionArguments $value 'set_value' 'snoop-uia-updated'
    [void](Send-UiAction $valueArguments 'ApprovedOnce')
    [void](Wait-FixtureFile 'state.json' { param($state) $state.value -ceq $valueArguments.value })
    $valueInfo = Invoke-UiTool inspect_uia_element $valueIdentity
    Assert-Condition ($valueInfo.value -ceq $valueArguments.value) 'UIA did not read back the approved value.'

    [void](Send-UiAction (New-ActionArguments $toggle 'toggle') 'ApprovedOnce')
    [void](Wait-FixtureFile 'state.json' { param($state) $state.toggleState -eq $true })
    $toggleInfo = Invoke-UiTool inspect_uia_element @{ attachmentId = $attachmentId; elementHandle = $toggle.elementHandle }
    Assert-Condition ($toggleInfo.toggleState -ceq 'On') 'UIA did not read back the approved toggle state.'
    Invoke-UiTool invoke_uia_element (New-ActionArguments $invoke 'toggle') -ExpectedError 'NOT_SUPPORTED'
    [void](Send-UiAction (New-ActionArguments $remove 'invoke') 'ApprovedOnce')
    $finalState = Wait-FixtureFile 'state.json' { param($state) $state.staleRemoved -eq $true }
    Assert-Condition ($finalState.invokeCount -eq 1) 'An Invoke replay dispatched the action again.'
    Invoke-UiTool inspect_uia_element @{ attachmentId = $attachmentId; elementHandle = $stale.elementHandle } -ExpectedError 'STALE_HANDLE'
    Write-Host 'PASS explicit single-action approval, Invoke, SetValue, Toggle, exact replay, unsupported patterns and stale elements'

    if ($TestWritableWindow) {
        $longValue = $names['Snoop UIA Long Value']
        Assert-Condition ($null -ne $longValue) 'The selected-window tree omitted the editable long value fixture control.'
        $longIdentity = @{ attachmentId = $attachmentId; elementHandle = $longValue.elementHandle }
        $longPrefix = 'x' * 256
        [void](Wait-FixtureFile 'ready.json.value' { param($state) $state.value -ceq ($longPrefix + 'original') })
        $longInfo = Invoke-UiTool inspect_uia_element $longIdentity
        Assert-Condition ($longInfo.value -ceq $longPrefix -and $longInfo['valueTruncated'] -eq $true -and $longInfo.isReadOnly -eq $false) `
            'Long value inspection must return a bounded preview and identify the clipped text.'
        $checkLongPreview = {
            param($preview)
            Assert-Condition ($preview['before'] -ceq $longPrefix -and $preview['beforeTruncated'] -eq $true) `
                'Long action preview must return a bounded prefix and identify the clipped text.'
        }
        Send-UiAction (New-ActionArguments $longValue 'set_value' 'rejected-drift') 'ApprovedOnce' 'TARGET_CHANGED' -CheckPreview $checkLongPreview -BeforeDecision {
            $fixtureProcess.StandardInput.WriteLine('DRIFT_LONG_VALUE1')
            $fixtureProcess.StandardInput.Flush()
            [void](Wait-FixtureFile 'ready.json.value' { param($state) $state.value -ceq ($longPrefix + 'drift') })
        }
        [void](Wait-FixtureFile 'ready.json.value' { param($state) $state.value -ceq ($longPrefix + 'drift') })
        [void](Send-UiAction (New-ActionArguments $longValue 'set_value' 'short replacement') 'ApprovedOnce' -CheckPreview $checkLongPreview)
        [void](Wait-FixtureFile 'ready.json.value' { param($state) $state.value -ceq 'short replacement' })
        $longInfo = Invoke-UiTool inspect_uia_element $longIdentity
        Assert-Condition ($longInfo.value -ceq 'short replacement' -and $longInfo['valueTruncated'] -eq $false) `
            'The replacement should be reported as a complete value.'
        Write-Host 'PASS long editable UIA values expose bounded previews, reject changed suffixes and accept short replacements'

        $workerProcess = Get-SessionWorker
        Send-UiAction (New-ActionArguments $value 'set_value' 'after-close') 'ApprovedOnce' 'TARGET_EXITED' -BeforeDecision {
            $fixtureProcess.StandardInput.WriteLine('CLOSE_SELECTED1')
            $fixtureProcess.StandardInput.Flush()
            Assert-Condition ($workerProcess.WaitForExit(5000) -and !$fixtureProcess.HasExited) `
                'Closing the selected window did not retire the Worker while keeping the fixture process live.'
        }
        Invoke-UiTool list_uia_windows -ExpectedError 'TARGET_EXITED'
        Invoke-UiTool inspect_uia_element $valueIdentity -ExpectedError 'TARGET_EXITED'
        Invoke-UiTool invoke_uia_element (New-ActionArguments $value 'set_value' 'after-close') -ExpectedError 'TARGET_EXITED'
        [void](Wait-FixtureFile 'state.json' { param($state) $state.value -ceq $valueArguments.value })
        Write-Host 'PASS selected external window preserves same-process sibling and password scope and retires on close during approval'
    }

    Assert-PrototypeShutdown
} finally {
    if ($null -ne $http) { $http.Dispose() }
    if ($hostStarted -and !$hostProcess.HasExited) {
        $hostProcess.Kill($true)
        [void]$hostProcess.WaitForExit(5000)
    }
    $hostProcess.Dispose()
    foreach ($ownedProcess in @($workerProcess, $fixtureProcess, $unselectedProcess)) {
        if ($null -ne $ownedProcess) {
            if (!$ownedProcess.HasExited) {
                $ownedProcess.Kill()
                [void]$ownedProcess.WaitForExit(5000)
            }
            $ownedProcess.Dispose()
        }
    }
    if (Test-Path -LiteralPath $stateDirectory -PathType Container) {
        Remove-Item -LiteralPath $stateDirectory -Recurse -Force
    }
}
