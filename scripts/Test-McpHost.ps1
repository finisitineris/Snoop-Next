#Requires -Version 7.2

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$HostPath,
    [string]$WpfFixturePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $HostPath -PathType Leaf)) {
    throw "MCP Host executable is missing: $HostPath"
}
$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$protocolVersion = '2026-07-28'
$mcpJsonDateKind = (Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')
if ($WpfFixturePath) {
    if (-not (Test-Path -LiteralPath $WpfFixturePath -PathType Leaf)) {
        throw "WPF fixture executable is missing: $WpfFixturePath"
    }
    $WpfFixturePath = (Resolve-Path -LiteralPath $WpfFixturePath).ProviderPath
}

function New-LoopbackListener([int]$ListenPort) {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $ListenPort)
    $listener.ExclusiveAddressUse = $true
    $listener.Start()
    return $listener
}

function Start-McpHost([int]$ListenPort, [string]$ControlVersion, [int]$ExtraConfiguredPort = 0,
                      [switch]$KeepInputOpen, [switch]$IncludeInputPreamble) {
    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo.FileName = $hostExecutable
    $process.StartInfo.ArgumentList.Add($ListenPort.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.CreateNoWindow = $true
    $process.StartInfo.RedirectStandardInput = $true
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.RedirectStandardError = $true
    if ($IncludeInputPreamble) {
        $process.StartInfo.StandardInputEncoding = [System.Text.UTF8Encoding]::new($true)
    }
    if ($ExtraConfiguredPort -ne 0) {
        $process.StartInfo.Environment['Kestrel__Endpoints__Inherited__Url'] = "http://127.0.0.1:$ExtraConfiguredPort"
    }

    $started = $false
    try {
        $started = $process.Start()
        if (-not $started) { throw 'MCP Host process could not be started.' }
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($ControlVersion) {
            $process.StandardInput.WriteLine($ControlVersion)
            $process.StandardInput.Flush()
        } elseif (-not $KeepInputOpen) {
            $process.StandardInput.Close()
        }
        return @{
            Process = $process
            Stderr = $stderr
            Output = [System.Text.StringBuilder]::new()
            Cancellations = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        }
    } catch {
        if ($started) { Remove-SmokeProcess $process } else { $process.Dispose() }
        throw
    }
}

function Assert-StartupStatus($Instance, [string]$Expected) {
    $line = $Instance.Process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(15000)) { throw "MCP Host did not report $Expected within 15 seconds." }
    if ($line.Result -cne $Expected) {
        $actual = if ($line.Result -cin @('READY', 'PORT_IN_USE', 'START_FAILED')) { $line.Result } else { 'missing or unrecognized' }
        throw "Expected startup status $Expected, received $actual."
    }
}

function Write-McpControlLine($Instance, [string]$Line) {
    $Instance.Process.StandardInput.WriteLine($Line)
    $Instance.Process.StandardInput.Flush()
}

function Read-McpControlFrame($Instance) {
    $timeout = [System.Diagnostics.Stopwatch]::StartNew()
    while ($timeout.ElapsedMilliseconds -lt 5000) {
        $line = $Instance.Process.StandardOutput.ReadLineAsync()
        if (-not $line.Wait([Math]::Max(0, 5000 - [int]$timeout.ElapsedMilliseconds)) -or $null -eq $line.Result) { break }
        if ($line.Result.StartsWith("AUDIT2`t", [StringComparison]::Ordinal)) {
            [void]$Instance.Output.AppendLine($line.Result)
            continue
        }
        return $line.Result
    }
    throw 'MCP Host did not send a control frame within 5 seconds.'
}

function Assert-McpClientCommand($Instance, [string]$Command, [string]$ClientId, [string]$Expected) {
    Write-McpControlLine $Instance $Command
    $line = Read-McpControlFrame $Instance
    if ($line -cmatch '\AATTACH_CANCEL1\t([0-9a-f]{32})\z') {
        if (-not $Instance.Cancellations.Add($Matches[1])) { throw 'MCP Host emitted a duplicate cancellation.' }
        $line = Read-McpControlFrame $Instance
    }
    if ($line -cne "CLIENT1`t$ClientId`t$Expected") {
        throw "MCP Host returned an unexpected client control acknowledgment. Expected $Expected."
    }
}

function New-McpToken {
    return [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
}

function Assert-McpHostExited($Instance, [string[]]$PrivateValues = @()) {
    $remainingOutput = $Instance.Process.StandardOutput.ReadToEndAsync()
    if (-not $Instance.Process.WaitForExit(10000)) { throw 'MCP Host did not exit within 10 seconds.' }
    if (-not $Instance.Stderr.Wait(1000)) { throw 'MCP Host did not close stderr.' }
    if (-not $remainingOutput.Wait(1000)) { throw 'MCP Host did not close stdout.' }
    if ($Instance.Cancellations.Count -ne 0) { throw 'MCP Host emitted an unexpected prompt cancellation.' }
    [void]$Instance.Output.Append($remainingOutput.Result)
    $stdout = $Instance.Output.ToString()
    foreach ($value in $PrivateValues) {
        if ($value -and ($stdout.Contains($value, [StringComparison]::OrdinalIgnoreCase) -or
                $Instance.Stderr.Result.Contains($value, [StringComparison]::OrdinalIgnoreCase))) {
            throw 'MCP Host exposed a bearer credential or private request or process metadata.'
        }
    }
}

function Assert-McpAudit($Instance, [hashtable]$ExpectedRecords, [int]$ExpectedRequestDenials = -1) {
    $records = @{}
    $requestDenials = 0
    $reader = [System.IO.StringReader]::new($Instance.Output.ToString())
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            $fields = $line -csplit '\t'
            if ($fields.Count -ne 6 -or $fields[0] -cne 'AUDIT2' -or
                $fields[2] -cnotin @('Request', 'ListProcesses', 'RequestAttach', 'GetVisualTree', 'InspectElement', 'GetProperties',
                    'SetProperty', 'InvokeElement') -or
                $fields[3] -cnotin @('Succeeded', 'Denied', 'InvalidValue', 'StaleCursor', 'RateLimited', 'InspectorError', 'Cancelled',
                    'Approved', 'ConsentBusy', 'TargetExited', 'TimedOut', 'TargetNotAttached', 'StaleHandle', 'TargetChanged') -or
                $fields[4] -cnotmatch '\A[0-9a-f]{32}\z' -or $fields[5] -cnotmatch '\A(?:[0-9a-f]{32}|-)\z') {
                throw 'MCP Host emitted an invalid audit record.'
            }
            $timestamp = [DateTimeOffset]::MinValue
            $utcStyles = [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal
            if (-not [DateTimeOffset]::TryParseExact($fields[1], "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                    [System.Globalization.CultureInfo]::InvariantCulture, $utcStyles, [ref]$timestamp)) {
                throw 'MCP Host emitted an invalid audit timestamp.'
            }
            if ($fields[2] -ceq 'Request' -and $fields[3] -ceq 'Denied') {
                if ($fields[5] -cne '-') { throw 'A rejected HTTP request was incorrectly attributed to a client.' }
                $requestDenials++
            }
            if ($fields[2] -cne 'Request') {
                if ($records.ContainsKey($fields[4])) { throw 'MCP Host audited a tool call more than once.' }
                $records.Add($fields[4], @($fields[3], $fields[5], $fields[2]))
            }
        }
    } finally {
        $reader.Dispose()
    }

    if ($requestDenials -eq 0) { throw 'MCP Host did not audit an unauthenticated request.' }
    if ($ExpectedRequestDenials -ge 0 -and ($requestDenials -ne $ExpectedRequestDenials -or $records.Count -ne $ExpectedRecords.Count)) {
        throw 'MCP Host did not emit exactly one audit entry for each request.'
    }
    foreach ($expected in $ExpectedRecords.GetEnumerator()) {
        $actual = $records[$expected.Key]
        $action = if ($expected.Value.Count -eq 3) { $expected.Value[2] } else { 'ListProcesses' }
        if ($null -eq $actual -or $actual[0] -cne $expected.Value[0] -or $actual[1] -cne $expected.Value[1] -or $actual[2] -cne $action) {
            throw 'MCP Host did not correlate a tool call with its outcome and authenticated client.'
        }
    }
}

function Remove-SmokeProcess([System.Diagnostics.Process]$Process) {
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            $Process.Kill()
            [void]$Process.WaitForExit(5000)
        }
    } finally {
        $Process.Dispose()
    }
}

function Read-McpJson([string]$Json) {
    $parameters = @{ InputObject = $Json; AsHashtable = $true }
    if ($mcpJsonDateKind) { $parameters.DateKind = 'String' }
    return ConvertFrom-Json @parameters
}

function Invoke-McpRequest {
    param(
        [string]$Scenario,
        [int]$ExpectedStatus,
        [string]$RpcMethod = 'server/discover',
        [string]$UriPath = '/mcp',
        [System.Net.Http.HttpMethod]$HttpMethod = [System.Net.Http.HttpMethod]::Post,
        [hashtable]$Headers = @{},
        [string]$ToolName,
        [hashtable]$ToolArguments = @{},
        [string]$ClientName = 'Snoop.McpHost.Smoke',
        [switch]$ReadRpcError,
        [switch]$Begin,
        [System.Threading.CancellationToken]$CancellationToken = [System.Threading.CancellationToken]::None
    )

    $request = [System.Net.Http.HttpRequestMessage]::new($HttpMethod, "http://127.0.0.1:$port$UriPath")
    try {
        foreach ($header in $Headers.GetEnumerator()) {
            if (-not $request.Headers.TryAddWithoutValidation($header.Key, [string[]]$header.Value)) {
                throw "Failed to construct test request header $($header.Key)."
            }
        }
        $request.Headers.Accept.ParseAdd('application/json, text/event-stream')
        $request.Headers.Add('MCP-Protocol-Version', $protocolVersion)
        if ($HttpMethod -eq [System.Net.Http.HttpMethod]::Post) {
            $request.Headers.Add('Mcp-Method', $RpcMethod)
            $rpcParams = @{
                _meta = @{
                    'io.modelcontextprotocol/protocolVersion' = $protocolVersion
                        'io.modelcontextprotocol/clientInfo' = @{ name = $ClientName; version = '1.0' }
                    'io.modelcontextprotocol/clientCapabilities' = @{}
                }
            }
            if ($ToolName) {
                $request.Headers.Add('Mcp-Name', $ToolName)
                $rpcParams.name = $ToolName
                $rpcParams.arguments = $ToolArguments
            }
            $message = @{
                jsonrpc = '2.0'
                id = 1
                method = $RpcMethod
                params = $rpcParams
            } | ConvertTo-Json -Compress -Depth 8
            $request.Content = [System.Net.Http.StringContent]::new($message, [System.Text.Encoding]::UTF8, 'application/json')
        }

        $response = $client.SendAsync($request, $CancellationToken)
    } catch {
        $request.Dispose()
        throw
    }

    $pending = @{ Request = $request; Response = $response }
    if ($Begin) { return $pending }
    return Complete-McpRequest $pending $Scenario $ExpectedStatus -ReadRpcError:$ReadRpcError
}

function Complete-McpRequest($Pending, [string]$Scenario, [int]$ExpectedStatus, [switch]$ReadRpcError) {
    try {
        $response = $Pending.Response.GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne $ExpectedStatus) {
                throw "$Scenario returned HTTP $([int]$response.StatusCode), expected $ExpectedStatus."
            }
            if ($ExpectedStatus -eq 401 -and [string]$response.Headers.WwwAuthenticate -cne 'Bearer') {
                throw "$Scenario did not advertise bearer authentication."
            }
            if ($ExpectedStatus -ne 200 -and -not $ReadRpcError) { return }
            if ($response.Headers.Contains('Mcp-Session-Id')) { throw "$Scenario created a protocol session." }

            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            switch ($response.Content.Headers.ContentType.MediaType) {
                'application/json' { return Read-McpJson $body }
                'text/event-stream' {
                    foreach ($event in ($body -split '\r?\n\r?\n')) {
                        $data = ($event -split '\r?\n' | Where-Object { $_.StartsWith('data:') } |
                            ForEach-Object { $_.Substring(5).TrimStart(' ') }) -join "`n"
                        if ($data) {
                            $reply = Read-McpJson $data
                            if ($reply['id'] -eq 1) { return $reply }
                        }
                    }
                    throw "$Scenario produced no matching JSON-RPC response in its event stream."
                }
                default { throw "$Scenario returned an unexpected content type." }
            }
        } finally {
            $response.Dispose()
        }
    } finally {
        $Pending.Request.Dispose()
    }
}

function Get-McpListeners([int]$ListenPort) {
    [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object { $_.Port -eq $ListenPort }
}

function Assert-ObjectFields([object]$Value, [string[]]$Fields, [string]$Scenario) {
    if ($Value -isnot [System.Collections.IDictionary] -or $Value.Count -ne $Fields.Count) {
        throw "$Scenario returned an unexpected object shape."
    }
    foreach ($field in $Fields) {
        if ($Value.Keys -cnotcontains $field) { throw "$Scenario omitted the $field field." }
    }
}

function Read-McpUtc([object]$Value, [string]$Scenario) {
    if ($Value -isnot [string] -or $Value -cnotmatch '(Z|\+00:00)$') {
        throw "$Scenario did not return a UTC timestamp."
    }
    return [DateTimeOffset]::Parse($Value, [System.Globalization.CultureInfo]::InvariantCulture).UtcDateTime
}

function Invoke-ListProcesses([string]$Scenario, [hashtable]$ToolArguments, [string]$ExpectedError,
                              [ref]$RequestId, [string]$ClientName = 'Snoop.McpHost.Smoke',
                              [hashtable]$Headers = $authorization) {
    $parameters = @{
        Scenario = $Scenario
        ExpectedStatus = 200
        RpcMethod = 'tools/call'
        Headers = $Headers
        ToolName = 'list_processes'
        ToolArguments = $ToolArguments
        ClientName = $ClientName
    }
    $reply = Invoke-McpRequest @parameters
    if ($reply['jsonrpc'] -cne '2.0' -or $reply['id'] -ne 1 -or $reply['error']) {
        throw "$Scenario did not produce a successful JSON-RPC response."
    }
    $result = $reply['result']
    $envelope = $result['structuredContent']
    Assert-ObjectFields $envelope @('schemaVersion', 'requestId', 'attachmentId', 'ok', 'data', 'error') $Scenario
    if ($envelope['schemaVersion'] -cne '1.0' -or $envelope['requestId'] -isnot [string] -or
        [string]::IsNullOrWhiteSpace($envelope['requestId']) -or $envelope['ok'] -isnot [bool] -or
        $null -ne $envelope['attachmentId']) {
        throw "$Scenario returned invalid response metadata."
    }
    if ($null -ne $RequestId) { $RequestId.Value = $envelope['requestId'] }

    if ($ExpectedError) {
        Assert-ObjectFields $envelope['error'] @('code', 'message', 'retryable') $Scenario
        if ($result['isError'] -ne $true -or $envelope['ok'] -or $null -ne $envelope['data'] -or
            $envelope['error']['code'] -cne $ExpectedError -or
            [string]::IsNullOrWhiteSpace($envelope['error']['message']) -or $envelope['error']['retryable'] -isnot [bool]) {
            throw "$Scenario did not return the expected $ExpectedError tool error."
        }
        return
    }

    if ($result['isError'] -eq $true -or -not $envelope['ok'] -or $null -ne $envelope['error']) {
        throw "$Scenario did not return a successful discovery result."
    }
    $data = $envelope['data']
    Assert-ObjectFields $data @('items', 'nextCursor', 'capturedUtc', 'partial') $Scenario
    [void](Read-McpUtc $data['capturedUtc'] $Scenario)
    if ($data['items'] -isnot [array] -or $data['partial'] -isnot [bool] -or
        ($null -ne $data['nextCursor'] -and ($data['nextCursor'] -isnot [string] -or [string]::IsNullOrWhiteSpace($data['nextCursor'])))) {
        throw "$Scenario returned invalid page metadata."
    }
    foreach ($item in $data['items']) {
        Assert-ObjectFields $item @('pid', 'name', 'processStartUtc', 'architecture') $Scenario
        if (($item['pid'] -isnot [long] -and $item['pid'] -isnot [int]) -or $item['pid'] -le 0 -or
            $item['name'] -isnot [string] -or [string]::IsNullOrWhiteSpace($item['name']) -or
            $item['architecture'] -cnotin @('x86', 'x64', 'arm64', 'unknown')) {
            throw "$Scenario returned invalid process metadata."
        }
        [void](Read-McpUtc $item['processStartUtc'] $Scenario)
    }
    return $data
}

function Assert-ToolError([object]$Reply, [string]$Scenario, [string]$ExpectedError, [string]$ExpectedCorrelation = '') {
    if ($Reply['jsonrpc'] -cne '2.0' -or $Reply['id'] -ne 1 -or $Reply['error']) {
        throw "$Scenario did not produce a successful JSON-RPC response."
    }
    $result = $Reply['result']
    $envelope = $result['structuredContent']
    Assert-ObjectFields $envelope @('schemaVersion', 'requestId', 'attachmentId', 'ok', 'data', 'error') $Scenario
    if ($envelope['schemaVersion'] -cne '1.0' -or $envelope['requestId'] -cnotmatch '\A[0-9a-f]{32}\z' -or
        ($ExpectedCorrelation -and $envelope['requestId'] -cne $ExpectedCorrelation) -or
        $envelope['ok'] -isnot [bool] -or $null -ne $envelope['attachmentId']) {
        throw "$Scenario returned invalid response metadata."
    }
    Assert-ObjectFields $envelope['error'] @('code', 'message', 'retryable') $Scenario
    if ($result['isError'] -ne $true -or $envelope['ok'] -or $null -ne $envelope['data'] -or
        $envelope['error']['code'] -cne $ExpectedError -or
        [string]::IsNullOrWhiteSpace($envelope['error']['message']) -or $envelope['error']['retryable'] -isnot [bool]) {
        throw "$Scenario did not return the expected $ExpectedError tool error."
    }
    return $envelope['requestId']
}

function Test-VisualTreeRead([hashtable]$Headers, [string]$ClientId, [hashtable]$ExpectedAudit,
                             [string]$Attachment, [string]$Root, [string]$Cursor) {
    $call = @{ RpcMethod = 'tools/call'; ToolName = 'get_visual_tree' }
    $valid = @{ attachmentId = $Attachment; depth = 0; pageSize = 1 }
    Invoke-McpRequest 'Unauthenticated visual tree read' 401 @call -ToolArguments $valid

    $missing = Invoke-McpRequest 'Unattached visual tree read' 200 @call -Headers $Headers -ToolArguments (
        $valid + @{ root = $Root; cursor = $Cursor })
    $missingId = Assert-ToolError $missing 'Unattached visual tree read' 'TARGET_NOT_ATTACHED'
    $ExpectedAudit.Add($missingId, @('TargetNotAttached', $ClientId, 'GetVisualTree'))
    $upperBounds = @{
        attachmentId = $Attachment.ToUpperInvariant()
        depth = 6
        pageSize = 250
        root = $null
        cursor = $null
    }
    $missingWithNulls = Invoke-McpRequest 'Unattached visual tree read with null options' 200 @call -Headers $Headers -ToolArguments $upperBounds
    $nullsId = Assert-ToolError $missingWithNulls 'Unattached visual tree read with null options' 'TARGET_NOT_ATTACHED'
    $ExpectedAudit.Add($nullsId, @('TargetNotAttached', $ClientId, 'GetVisualTree'))

    $cases = @(
        @{ Scenario = 'Missing attachment ID'; Fields = @{}; Omit = 'attachmentId' }
        @{ Scenario = 'Empty attachment ID'; Fields = @{ attachmentId = [Guid]::Empty.ToString('D') } }
        @{ Scenario = 'Attachment ID without hyphens'; Fields = @{ attachmentId = $Attachment.Replace('-', '') } }
        @{ Scenario = 'Fractional visual tree depth'; Fields = @{ depth = 0.5 } }
        @{ Scenario = 'Visual tree depth above the limit'; Fields = @{ depth = 7 } }
        @{ Scenario = 'Visual tree page size below the limit'; Fields = @{ pageSize = 0 } }
        @{ Scenario = 'Visual tree page size as a string'; Fields = @{ pageSize = '1' } }
        @{ Scenario = 'Invalid visual tree root characters'; Fields = @{ root = "$Root." } }
        @{ Scenario = 'Oversize visual tree cursor'; Fields = @{ cursor = $Cursor.PadRight(257, 'x') } }
        @{ Scenario = 'Unrecognized visual tree argument'; Fields = @{ clientLabel = $Root } }
    )
    foreach ($case in $cases) {
        $arguments = $valid.Clone()
        foreach ($field in $case.Fields.GetEnumerator()) {
            $arguments[$field.Key] = $field.Value
        }
        if ($case['Omit']) { $arguments.Remove($case['Omit']) }

        $scenario = $case.Scenario
        $reply = Invoke-McpRequest $scenario 200 @call -Headers $Headers -ToolArguments $arguments
        $invalidId = Assert-ToolError $reply $scenario 'INVALID_VALUE'
        $ExpectedAudit.Add($invalidId, @('InvalidValue', $ClientId, 'GetVisualTree'))
    }
}

function Test-ElementInspection([hashtable]$Headers, [string]$ClientId, [hashtable]$ExpectedAudit,
                                [string]$Attachment, [string]$Handle) {
    $call = @{ RpcMethod = 'tools/call'; ToolName = 'inspect_element' }
    $valid = @{ attachmentId = $Attachment.ToUpperInvariant(); elementHandle = $Handle }
    Invoke-McpRequest 'Unauthenticated element inspection' 401 @call -ToolArguments $valid

    $missing = Invoke-McpRequest 'Element inspection without a live attachment' 200 @call -Headers $Headers -ToolArguments $valid
    $missingId = Assert-ToolError $missing 'Element inspection without a live attachment' 'TARGET_NOT_ATTACHED'
    $ExpectedAudit.Add($missingId, @('TargetNotAttached', $ClientId, 'InspectElement'))

    $cases = @(
        @{ Scenario = 'Missing element handle'; Arguments = @{ attachmentId = $Attachment } }
        @{ Scenario = 'Null element handle'; Arguments = @{ attachmentId = $Attachment; elementHandle = $null } }
        @{ Scenario = 'Numeric element handle'; Arguments = @{ attachmentId = $Attachment; elementHandle = 1 } }
        @{ Scenario = 'Invalid element handle characters'; Arguments = @{ attachmentId = $Attachment; elementHandle = "$Handle." } }
        @{ Scenario = 'Oversize element handle'; Arguments = @{ attachmentId = $Attachment; elementHandle = $Handle.PadRight(129, 'x') } }
        @{ Scenario = 'Extra element inspection argument'; Arguments = ($valid + @{ scope = $Handle }) }
    )
    foreach ($case in $cases) {
        $reply = Invoke-McpRequest $case.Scenario 200 @call -Headers $Headers -ToolArguments $case.Arguments
        $invalidId = Assert-ToolError $reply $case.Scenario 'INVALID_VALUE'
        $ExpectedAudit.Add($invalidId, @('InvalidValue', $ClientId, 'InspectElement'))
    }
}

function Test-PropertyRead([hashtable]$Headers, [string]$ClientId, [hashtable]$ExpectedAudit,
                           [string]$Attachment, [string]$Handle, [string]$PrivateFilter) {
    $call = @{ RpcMethod = 'tools/call'; ToolName = 'get_properties' }
    $valid = @{ attachmentId = $Attachment.ToUpperInvariant(); elementHandle = $Handle }
    Invoke-McpRequest 'Unauthenticated property read' 401 @call -ToolArguments $valid

    foreach ($options in @(@{}, @{ filter = $null; pageSize = 1 }, @{ filter = $PrivateFilter; pageSize = 32 })) {
        $reply = Invoke-McpRequest 'Property read without a live attachment' 200 @call -Headers $Headers -ToolArguments ($valid + $options)
        $unattachedId = Assert-ToolError $reply 'Property read without a live attachment' 'TARGET_NOT_ATTACHED'
        $ExpectedAudit.Add($unattachedId, @('TargetNotAttached', $ClientId, 'GetProperties'))
    }

    $cases = @(
        @{ Scenario = 'Property read without a handle'; Arguments = @{ attachmentId = $Attachment } }
        @{ Scenario = 'Empty property filter'; Arguments = ($valid + @{ filter = '' }) }
        @{ Scenario = 'Punctuation in property filter'; Arguments = ($valid + @{ filter = "$PrivateFilter." }) }
        @{ Scenario = 'Oversize property filter'; Arguments = ($valid + @{ filter = $PrivateFilter.PadRight(65, 'x') }) }
        @{ Scenario = 'Property page size below the limit'; Arguments = ($valid + @{ pageSize = 0 }) }
        @{ Scenario = 'Property page size above the limit'; Arguments = ($valid + @{ pageSize = 33 }) }
        @{ Scenario = 'Property page size as a string'; Arguments = ($valid + @{ pageSize = '1' }) }
        @{ Scenario = 'Extra property read argument'; Arguments = ($valid + @{ cursor = $Handle }) }
    )
    foreach ($case in $cases) {
        $reply = Invoke-McpRequest $case.Scenario 200 @call -Headers $Headers -ToolArguments $case.Arguments
        $invalidId = Assert-ToolError $reply $case.Scenario 'INVALID_VALUE'
        $ExpectedAudit.Add($invalidId, @('InvalidValue', $ClientId, 'GetProperties'))
    }
}

function Test-WritePolicy($Instance, [string]$ClientId, [string]$Token) {
    $call = @{ RpcMethod = 'tools/call'; ToolName = 'set_property' }
    $headers = @{ Authorization = "Bearer $Token" }
    $arguments = @{
        attachmentId = [Guid]::NewGuid().ToString('D')
        elementHandle = 'audit-write-handle-' + [Guid]::NewGuid().ToString('N')
        property = 'audit-write-name-' + [Guid]::NewGuid().ToString('N')
        value = @{ type = 'string'; value = 'audit-write-value-' + [Guid]::NewGuid().ToString('N') }
        mode = 'preserve_binding'
        requestId = [Guid]::NewGuid().ToString('N')
    }
    $privateValues = @($Token, $arguments.attachmentId, $arguments.elementHandle, $arguments.property,
        $arguments.value.value, $arguments.requestId)
    $invokeCall = @{ RpcMethod = 'tools/call'; ToolName = 'invoke_element' }
    $invokeArguments = @{
        attachmentId = $arguments.attachmentId
        elementHandle = $arguments.elementHandle
        action = 'scroll_into_view'
        requestId = [Guid]::NewGuid().ToString('N')
    }
    $privateValues += $invokeArguments.requestId
    Invoke-McpRequest 'Unauthenticated property write' 401 @call -ToolArguments $arguments

    $overwrite = $arguments.Clone()
    $overwrite.mode = 'overwrite_local'
    $malformed = @{ property = $arguments.property; value = $arguments.value.value; requestId = $arguments.requestId }
    $cases = @(
        @{ Scenario = 'Unattached property write'; Arguments = $arguments }
        @{ Scenario = 'Repeated property write'; Arguments = $arguments }
        @{ Scenario = 'Overwrite-local property write'; Arguments = $overwrite }
        @{ Scenario = 'Malformed property write'; Arguments = $malformed }
    )
    $expectedAudit = @{}
    foreach ($case in $cases) {
        $reply = Invoke-McpRequest $case.Scenario 200 @call -Headers $headers -ToolArguments $case.Arguments
        $denialId = Assert-ToolError $reply $case.Scenario 'PERMISSION_DENIED'
        if ($reply['result']['structuredContent']['error']['retryable'] -ne $false -or
            $expectedAudit.ContainsKey($denialId) -or $denialId -ceq $arguments.requestId) {
            throw "$($case.Scenario) must return a non-retryable denial with a new Host request ID."
        }
        $serializedReply = $reply | ConvertTo-Json -Compress -Depth 12
        foreach ($value in $privateValues) {
            if ($serializedReply.Contains($value, [StringComparison]::OrdinalIgnoreCase)) {
                throw "$($case.Scenario) echoed private request metadata."
            }
        }
        $expectedAudit.Add($denialId, @('Denied', $ClientId, 'SetProperty'))
    }
    $reply = Invoke-McpRequest 'Read-only scroll action' 200 @invokeCall -Headers $headers -ToolArguments $invokeArguments
    $denialId = Assert-ToolError $reply 'Read-only scroll action' 'PERMISSION_DENIED'
    $expectedAudit.Add($denialId, @('Denied', $ClientId, 'InvokeElement'))

    $modeId = [Guid]::NewGuid().ToString('N')
    Assert-McpClientCommand $Instance "WRITE_MODE1`t$modeId`t1" $modeId 'WriteRequestsAllowed'
    $reviewCases = @(
        @{ Scenario = 'Write review without owned target'; Arguments = $arguments; Code = 'TARGET_NOT_ATTACHED'; Outcome = 'TargetNotAttached' }
        @{ Scenario = 'Incomplete arguments to write review'; Arguments = $malformed; Code = 'INVALID_VALUE'; Outcome = 'InvalidValue' }
        @{ Scenario = 'Oversized property value'; Arguments = ($arguments.Clone()); Code = 'INVALID_VALUE'; Outcome = 'InvalidValue' }
        @{ Scenario = 'Property type and value disagree'; Arguments = ($arguments.Clone()); Code = 'INVALID_VALUE'; Outcome = 'InvalidValue' }
    )
    $reviewCases[2].Arguments.value = @{ type = 'string'; value = ('x' * 257) }
    $reviewCases[3].Arguments.value = @{ type = 'double'; value = $arguments.value.value }
    foreach ($case in $reviewCases) {
        $reply = Invoke-McpRequest $case.Scenario 200 @call -Headers $headers -ToolArguments $case.Arguments
        $reviewId = Assert-ToolError $reply $case.Scenario $case.Code
        $expectedAudit.Add($reviewId, @($case.Outcome, $ClientId, 'SetProperty'))
    }
    $badAction = $invokeArguments.Clone()
    $badAction.action = 'arbitrary_action'
    $extraArgument = $invokeArguments.Clone()
    $extraArgument.processId = 1
    $invokeCases = @(
        @{ Scenario = 'Scroll action without an owned attachment'; Arguments = $invokeArguments; Code = 'TARGET_NOT_ATTACHED'; Outcome = 'TargetNotAttached' }
        @{ Scenario = 'Action outside the scroll allowlist'; Arguments = $badAction; Code = 'INVALID_VALUE'; Outcome = 'InvalidValue' }
        @{ Scenario = 'Scroll action with extra argument'; Arguments = $extraArgument; Code = 'INVALID_VALUE'; Outcome = 'InvalidValue' }
    )
    foreach ($case in $invokeCases) {
        $reply = Invoke-McpRequest $case.Scenario 200 @invokeCall -Headers $headers -ToolArguments $case.Arguments
        $reviewId = Assert-ToolError $reply $case.Scenario $case.Code
        $expectedAudit.Add($reviewId, @($case.Outcome, $ClientId, 'InvokeElement'))
    }

    $modeId = [Guid]::NewGuid().ToString('N')
    Assert-McpClientCommand $Instance "WRITE_MODE1`t$modeId`t0" $modeId 'ReadOnly'
    $commandId = [Guid]::NewGuid().ToString('N')
    $grantId = [Guid]::NewGuid().ToString('N')
    Assert-McpClientCommand $Instance "WRITE_GRANT_REVOKE1`t$commandId`t$grantId" $commandId 'WriteGrantRevoked'
    $reply = Invoke-McpRequest 'Property write after returning to read-only' 200 @call -Headers $headers -ToolArguments $malformed
    $denialId = Assert-ToolError $reply 'Property write after returning to read-only' 'PERMISSION_DENIED'
    $expectedAudit.Add($denialId, @('Denied', $ClientId, 'SetProperty'))

    Assert-McpClientCommand $Instance "REMOVE1`t$ClientId" $ClientId 'Removed'
    Invoke-McpRequest 'Revoked credential property write' 401 @call -Headers $headers -ToolArguments $arguments
    $Instance.Process.StandardInput.Close()
    Assert-McpHostExited $Instance $privateValues
    if ($Instance.Process.ExitCode -ne 0) { throw 'Read-only MCP Host did not stop cleanly.' }
    Assert-McpAudit $Instance $expectedAudit -ExpectedRequestDenials 2
}

function Read-AttachPrompt($Instance, [string]$ClientId, [int]$ProcessId, [datetime]$StartUtc) {
    $fields = (Read-McpControlFrame $Instance) -csplit '\t'
    $culture = [System.Globalization.CultureInfo]::InvariantCulture
    if ($fields.Count -ne 5 -or $fields[0] -cne 'ATTACH1' -or $fields[1] -cnotmatch '\A[0-9a-f]{32}\z' -or
        $fields[2] -cne $ClientId -or $fields[3] -cne $ProcessId.ToString($culture) -or
        $fields[4] -cne $StartUtc.ToFileTimeUtc().ToString($culture)) {
        throw 'MCP Host did not prompt for the authenticated client and exact target instance.'
    }
    return $fields[1]
}

function Assert-AttachCancellation($Instance, [string]$Correlation) {
    if (-not $Instance.Cancellations.Remove($Correlation) -and
        (Read-McpControlFrame $Instance) -cne "ATTACH_CANCEL1`t$Correlation") {
        throw 'MCP Host did not cancel the pending launcher prompt.'
    }
}

function Test-McpAttachConsent($Instance, [System.Diagnostics.Process]$Target, [string]$FirstClientId,
                               [hashtable]$FirstHeaders, [string]$OtherClientId, [hashtable]$OtherHeaders,
                               [string]$PrivateRequestId, [hashtable]$ExpectedAudit) {
    $startUtc = $Target.StartTime.ToUniversalTime()
    $targetArgs = @{
        processId = $Target.Id
        processStartUtc = $startUtc.ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
        requestId = $PrivateRequestId
    }
    $attach = @{
        RpcMethod = 'tools/call'
        ToolName = 'request_attach'
        ClientName = $privateClient
    }
    Invoke-McpRequest 'Unauthenticated attach request' 401 @attach -ToolArguments $targetArgs
    $spoofed = Invoke-McpRequest 'Attach request with a self-reported client ID' 200 @attach -Headers $FirstHeaders `
        -ToolArguments ($targetArgs + @{ clientId = $OtherClientId })
    $spoofedId = Assert-ToolError $spoofed 'Self-reported client ID' 'INVALID_VALUE'
    $ExpectedAudit.Add($spoofedId, @('InvalidValue', $FirstClientId, 'RequestAttach'))

    $invalidArgs = $targetArgs.Clone()
    $invalidArgs.requestId = ('x' * 129)
    $invalid = Invoke-McpRequest 'Attach request with an oversized request ID' 200 @attach -Headers $FirstHeaders `
        -ToolArguments $invalidArgs
    [void](Assert-ToolError $invalid 'Oversized request ID' 'INVALID_VALUE')

    $staleArgs = $targetArgs.Clone()
    $staleArgs.processStartUtc = $startUtc.AddTicks(1).ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
    $stale = Invoke-McpRequest 'Attach request for a different process generation' 200 @attach -Headers $FirstHeaders `
        -ToolArguments $staleArgs
    $staleId = Assert-ToolError $stale 'Different process generation' 'TARGET_EXITED'
    $ExpectedAudit.Add($staleId, @('TargetExited', $FirstClientId, 'RequestAttach'))

    $pending = Invoke-McpRequest 'Attach approval' 200 @attach -Headers $FirstHeaders -ToolArguments $targetArgs -Begin
    $approvalId = Read-AttachPrompt $Instance $FirstClientId $Target.Id $startUtc
    $busy = Invoke-McpRequest 'Concurrent attach request' 200 @attach -Headers $OtherHeaders -ToolArguments $targetArgs
    $busyId = Assert-ToolError $busy 'Concurrent attach request' 'CONSENT_BUSY'
    $ExpectedAudit.Add($busyId, @('ConsentBusy', $OtherClientId, 'RequestAttach'))
    $staleCorrelation = [Guid]::NewGuid().ToString('N')
    Write-McpControlLine $Instance "ATTACH_RESULT1`t$staleCorrelation`tDenied"
    Write-McpControlLine $Instance "ATTACH_RESULT1`t$approvalId`tApproved"
    $start = (Read-McpControlFrame $Instance) -csplit '\t'
    if ($start.Count -ne 3 -or $start[0] -cne 'ATTACH_START1' -or $start[1] -cne $approvalId -or
        $start[2] -cnotmatch '\A[0-9a-f]{32}\z' -or $start[2] -ceq [Guid]::Empty.ToString('N')) {
        throw 'An approved request must begin a separate attachment and await its Probe.'
    }
    $launchBusy = Invoke-McpRequest 'Concurrent attach during Probe startup' 200 @attach -Headers $OtherHeaders -ToolArguments $targetArgs
    $launchBusyId = Assert-ToolError $launchBusy 'Concurrent attach during Probe startup' 'CONSENT_BUSY'
    $ExpectedAudit.Add($launchBusyId, @('ConsentBusy', $OtherClientId, 'RequestAttach'))
    Write-McpControlLine $Instance "ATTACH_LAUNCHED1`t$approvalId`tUnavailable"
    $unavailable = Complete-McpRequest $pending 'Approved attachment with no Probe' 200
    [void](Assert-ToolError $unavailable 'Approved attachment with no Probe' 'INSPECTOR_ERROR' -ExpectedCorrelation $approvalId)
    Assert-AttachCancellation $Instance $approvalId
    $ExpectedAudit.Add($approvalId, @('InspectorError', $FirstClientId, 'RequestAttach'))

    $deniedArgs = $targetArgs.Clone()
    $deniedArgs.processStartUtc = [DateTimeOffset]::new($startUtc).ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
    $pending = Invoke-McpRequest 'Attach denial' 200 @attach -Headers $OtherHeaders -ToolArguments $deniedArgs -Begin
    $denialId = Read-AttachPrompt $Instance $OtherClientId $Target.Id $startUtc
    Write-McpControlLine $Instance "ATTACH_RESULT1`t$denialId`tDenied"
    $denied = Complete-McpRequest $pending 'Attach denial' 200
    [void](Assert-ToolError $denied 'Attach denial' 'PERMISSION_DENIED' -ExpectedCorrelation $denialId)
    $ExpectedAudit.Add($denialId, @('Denied', $OtherClientId, 'RequestAttach'))
    Write-Host 'PASS MCP Host binds approval to the exact WPF target and refuses a session when the Probe cannot start'

    $pending = Invoke-McpRequest 'Unanswered attach request' 200 @attach -Headers $OtherHeaders -ToolArguments $targetArgs -Begin
    $expiredId = Read-AttachPrompt $Instance $OtherClientId $Target.Id $startUtc
    $expired = Complete-McpRequest $pending 'Unanswered attach request' 200
    [void](Assert-ToolError $expired 'Unanswered attach request' 'TIMEOUT' -ExpectedCorrelation $expiredId)
    Assert-AttachCancellation $Instance $expiredId
    $ExpectedAudit.Add($expiredId, @('TimedOut', $OtherClientId, 'RequestAttach'))
    Write-Host 'PASS MCP Host expires an unanswered approval and withdraws the prompt'

    $abort = [System.Threading.CancellationTokenSource]::new()
    try {
        $pending = Invoke-McpRequest 'Abandoned attach request' 200 @attach -Headers $OtherHeaders -ToolArguments $targetArgs `
            -CancellationToken $abort.Token -Begin
        $abandonedId = Read-AttachPrompt $Instance $OtherClientId $Target.Id $startUtc
        $abort.Cancel()
        try {
            [void](Complete-McpRequest $pending 'Abandoned attach request' 200)
            throw 'The HTTP client unexpectedly received a response after abandoning the pending prompt.'
        } catch [System.OperationCanceledException] {
            Assert-AttachCancellation $Instance $abandonedId
        }
        $ExpectedAudit.Add($abandonedId, @('Cancelled', $OtherClientId, 'RequestAttach'))
    } finally {
        $abort.Dispose()
    }

    $pending = Invoke-McpRequest 'Revoke a client with a pending attach request' 200 @attach -Headers $FirstHeaders `
        -ToolArguments $targetArgs -Begin
    $revokedId = Read-AttachPrompt $Instance $FirstClientId $Target.Id $startUtc
    Assert-McpClientCommand $Instance "REMOVE1`t$FirstClientId" $FirstClientId 'Removed'
    $revoked = Complete-McpRequest $pending 'Revoke pending attach' 200
    [void](Assert-ToolError $revoked 'Revoke pending attach' 'CLIENT_DISCONNECTED' -ExpectedCorrelation $revokedId)
    Assert-AttachCancellation $Instance $revokedId
    $ExpectedAudit.Add($revokedId, @('Cancelled', $FirstClientId, 'RequestAttach'))
    Write-McpControlLine $Instance "ATTACH_RESULT1`t$revokedId`tApproved"
    Invoke-McpRequest 'A revoked client cannot request another attach' 401 @attach -Headers $FirstHeaders -ToolArguments $targetArgs
    Write-Host 'PASS MCP Host clears prompts after caller disconnect or revocation and ignores a late approval'
}

function Start-WpfFixture([string]$Title) {
    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($WpfFixturePath)
    $startInfo.ArgumentList.Add($Title)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) { throw 'The WPF fixture could not be started.' }
    try {
        $wait = [System.Diagnostics.Stopwatch]::StartNew()
        while ($wait.ElapsedMilliseconds -lt 15000) {
            $process.Refresh()
            if ($process.HasExited) { throw "The WPF fixture exited with code $($process.ExitCode)." }
            if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -ceq $Title) {
                return $process
            }
            Start-Sleep -Milliseconds 50
        }
        throw 'The WPF fixture did not open its window within 15 seconds.'
    } catch {
        Remove-SmokeProcess $process
        throw
    }
}

$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(45)
$reservation = $null
$extraReservation = $null
$instance = $null
$firstFixture = $null
$secondFixture = $null

try {
    $reservation = New-LoopbackListener 0
    $port = ([System.Net.IPEndPoint]$reservation.LocalEndpoint).Port
    $extraReservation = New-LoopbackListener 0
    $extraPort = ([System.Net.IPEndPoint]$extraReservation.LocalEndpoint).Port
    $reservation.Stop()
    $reservation = $null

    $token = New-McpToken
    $secondToken = New-McpToken
    $clientId = [Guid]::NewGuid().ToString('N')
    $secondClientId = [Guid]::NewGuid().ToString('N')
    $authorization = @{ Authorization = "Bearer $token" }
    $secondAuthorization = @{ Authorization = "Bearer $secondToken" }

    $invalidStartups = @(
        @{ Line = $token; KeepInputOpen = $false }
        @{ Line = ''; KeepInputOpen = $false }
        @{ Line = 'invalid-control-version'; KeepInputOpen = $false }
        @{ Line = ''; KeepInputOpen = $true }
    )
    foreach ($invalidStartup in $invalidStartups) {
        $instance = Start-McpHost $port $invalidStartup.Line -KeepInputOpen:$invalidStartup.KeepInputOpen
        Assert-StartupStatus $instance 'START_FAILED'
        Assert-McpHostExited $instance @($invalidStartup.Line)
        $instance.Process.Dispose()
        $instance = $null
        if (@(Get-McpListeners $port).Count -ne 0) { throw 'Rejected startup left a listener running.' }
    }
    Write-Host 'PASS MCP Host requires the private launcher control handshake'

    $reservation = New-LoopbackListener $port
    # .NET Framework redirects stdin using the launcher's console encoding, which can emit a BOM.
    $instance = Start-McpHost $port 'CONTROL1' -IncludeInputPreamble
    Assert-StartupStatus $instance 'PORT_IN_USE'
    Assert-McpHostExited $instance
    $instance.Process.Dispose()
    $instance = $null
    $reservation.Stop()
    $reservation = $null

    $extraReservation.Stop()
    $extraReservation = $null
    $instance = Start-McpHost $port 'CONTROL1' $extraPort -IncludeInputPreamble
    Assert-StartupStatus $instance 'READY'
    $listeners = @(Get-McpListeners $port)
    if ($listeners.Count -ne 1 -or -not $listeners[0].Address.Equals([System.Net.IPAddress]::Loopback)) {
        throw 'MCP Host must listen only on IPv4 loopback.'
    }
    if (@(Get-McpListeners $extraPort).Count -ne 0) { throw 'Inherited Kestrel configuration added a second listener.' }
    Write-Host 'PASS MCP Host reports an occupied port and retries on loopback'

    $privateQuery = 'audit-query-' + [Guid]::NewGuid().ToString('N')
    $privateClient = 'audit-client-' + [Guid]::NewGuid().ToString('N')
    $privateSession = 'audit-session-' + [Guid]::NewGuid().ToString('N')
    $privateValues = @($token, $secondToken, $privateQuery, $privateClient, $privateSession)
    Invoke-McpRequest 'A credential has no access before registration' 401 -Headers $authorization
    Write-McpControlLine $instance "ADD1`t$clientId`t$token`textra"
    Invoke-McpRequest 'A malformed registration leaves the credential inactive' 401 -Headers $authorization
    Assert-McpClientCommand $instance "ADD1`t$clientId`t$token" $clientId 'Added'
    Assert-McpClientCommand $instance "ADD1`t$secondClientId`t$secondToken" $secondClientId 'Added'
    $duplicateToken = New-McpToken
    $duplicateId = [Guid]::NewGuid().ToString('N')
    $privateValues += $duplicateToken
    Assert-McpClientCommand $instance "ADD1`t$clientId`t$duplicateToken" $clientId 'Rejected'
    Assert-McpClientCommand $instance "ADD1`t$duplicateId`t$secondToken" $duplicateId 'Rejected'
    Invoke-McpRequest 'A rejected replacement credential has no access' 401 -Headers @{ Authorization = "Bearer $duplicateToken" }
    Write-Host 'PASS MCP Host requires explicit credential registration and rejects duplicate client IDs and tokens'

    Invoke-McpRequest 'Missing credential with a session ID' 401 -Headers @{ 'Mcp-Session-Id' = $privateSession }
    Invoke-McpRequest 'Wrong credential' 401 -Headers @{ Authorization = "Bearer $('0' * 64)" }
    Invoke-McpRequest 'Malformed credential' 401 -Headers @{ Authorization = "Basic $token" }
    Invoke-McpRequest 'Duplicate credentials' 401 -Headers @{ Authorization = @("Bearer $token", "Bearer $token") }
    Invoke-McpRequest 'Unauthenticated process listing' 401 -RpcMethod 'tools/call' -ToolName 'list_processes' `
        -ToolArguments @{ query = $privateQuery } -ClientName $privateClient
    Invoke-McpRequest 'Wrong HTTP authority' 403 -Headers ($authorization + @{ Host = "localhost:$port" })
    Invoke-McpRequest 'Browser origin' 403 -Headers ($authorization + @{ Origin = 'https://example.invalid' })
    Invoke-McpRequest 'Same-origin browser request' 403 -Headers ($authorization + @{ Origin = "http://127.0.0.1:$port" })
    Invoke-McpRequest 'Unknown route' 404 -UriPath '/not-mcp' -Headers $authorization
    Invoke-McpRequest 'Case-variant route' 404 -UriPath '/MCP' -Headers $authorization
    Invoke-McpRequest 'Trailing-slash route' 404 -UriPath '/mcp/' -Headers $authorization
    Invoke-McpRequest 'Legacy GET stream' 405 -HttpMethod ([System.Net.Http.HttpMethod]::Get) -Headers $authorization
    Write-Host 'PASS MCP Host checks credentials, authority, origin, route and HTTP method'

    $discovery = Invoke-McpRequest 'Authenticated discovery' 200 -Headers $authorization
    if ($discovery['jsonrpc'] -cne '2.0' -or $discovery['id'] -ne 1 -or
        $discovery['result']['supportedVersions'] -cnotcontains $protocolVersion -or
        -not $discovery['result']['_meta']['io.modelcontextprotocol/serverInfo']['name'] -or
        $discovery['result']['capabilities']['tools'] -isnot [System.Collections.IDictionary]) {
        throw 'Discovery did not expose the expected protocol, host identity and tools capability.'
    }
    $toolList = Invoke-McpRequest 'MCP tool catalog' 200 -RpcMethod 'tools/list' -Headers $authorization
    $tools = @($toolList['result']['tools'])
    $listTool = @($tools | Where-Object { $_['name'] -ceq 'list_processes' })
    $attachTool = @($tools | Where-Object { $_['name'] -ceq 'request_attach' })
    $treeTool = @($tools | Where-Object { $_['name'] -ceq 'get_visual_tree' })
    $inspectTool = @($tools | Where-Object { $_['name'] -ceq 'inspect_element' })
    $propertyTool = @($tools | Where-Object { $_['name'] -ceq 'get_properties' })
    $setPropertyTool = @($tools | Where-Object { $_['name'] -ceq 'set_property' })
    $invokeTool = @($tools | Where-Object { $_['name'] -ceq 'invoke_element' })
    if ($toolList['id'] -ne 1 -or $tools.Count -ne 7 -or $listTool.Count -ne 1 -or
        $attachTool.Count -ne 1 -or $treeTool.Count -ne 1 -or $inspectTool.Count -ne 1 -or
        $propertyTool.Count -ne 1 -or $setPropertyTool.Count -ne 1 -or $invokeTool.Count -ne 1) {
        throw 'The MCP Host must register the discovery, attachment, inspection, property write and element action tools.'
    }
    $tool = $listTool[0]
    $annotations = $tool['annotations']
    if ($annotations['readOnlyHint'] -ne $true -or $annotations['destructiveHint'] -ne $false -or
        $annotations['openWorldHint'] -ne $false) {
        throw 'The discovery tool did not advertise its read-only, local annotations.'
    }
    $input = $tool['inputSchema']
    $properties = $input['properties']
    Assert-ObjectFields $properties @('query', 'pageSize', 'cursor') 'The discovery tool input schema'
    if ($input['type'] -cne 'object' -or $input['additionalProperties'] -ne $false -or $input['required'] -or
        $properties['query']['type'] -cne 'string' -or $properties['query']['maxLength'] -ne 128 -or
        $properties['cursor']['type'] -cne 'string' -or $properties['pageSize']['type'] -cne 'integer' -or
        $properties['pageSize']['minimum'] -ne 1 -or $properties['pageSize']['maximum'] -ne 100) {
        throw 'The discovery tool did not advertise the expected input constraints.'
    }
    $attachInput = $attachTool[0]['inputSchema']
    $attachFields = @('processId', 'processStartUtc', 'requestId')
    Assert-ObjectFields $attachInput['properties'] $attachFields 'The attach approval tool input schema'
    if ($attachInput['type'] -cne 'object' -or $attachInput['additionalProperties'] -ne $false -or
        @($attachInput['required']).Count -ne 3 -or @($attachFields | Where-Object { $attachInput['required'] -cnotcontains $_ }).Count -ne 0) {
        throw 'The attach approval tool did not require the exact target and request fields.'
    }
    $treeAnnotations = $treeTool[0]['annotations']
    if ($treeAnnotations['readOnlyHint'] -ne $true -or $treeAnnotations['destructiveHint'] -ne $false -or
        $treeAnnotations['openWorldHint'] -ne $false -or $treeAnnotations['idempotentHint'] -ne $false) {
        throw 'The visual tree tool did not advertise its read-only, local annotations.'
    }
    $treeInput = $treeTool[0]['inputSchema']
    $treeProperties = $treeInput['properties']
    $treeRequired = @('attachmentId', 'depth', 'pageSize')
    Assert-ObjectFields $treeProperties ($treeRequired + @('root', 'cursor')) 'The visual tree tool input schema'
    if ($treeInput['type'] -cne 'object' -or $treeInput['additionalProperties'] -ne $false -or
        @($treeInput['required']).Count -ne 3 -or @($treeRequired | Where-Object { $treeInput['required'] -cnotcontains $_ }).Count -ne 0 -or
        $treeProperties['attachmentId']['type'] -cne 'string' -or
        $treeProperties['depth']['type'] -cne 'integer' -or $treeProperties['depth']['minimum'] -ne 0 -or $treeProperties['depth']['maximum'] -ne 6 -or
        $treeProperties['pageSize']['type'] -cne 'integer' -or $treeProperties['pageSize']['minimum'] -ne 1 -or $treeProperties['pageSize']['maximum'] -ne 250) {
        throw 'The visual tree tool did not advertise the expected input constraints.'
    }
    foreach ($field in @(@{ Name = 'root'; MaxLength = 128 }, @{ Name = 'cursor'; MaxLength = 256 })) {
        $shape = $treeProperties[$field.Name]
        if (@($shape['type']).Count -ne 2 -or $shape['type'] -cnotcontains 'string' -or $shape['type'] -cnotcontains 'null' -or
            $shape['minLength'] -ne 1 -or $shape['maxLength'] -ne $field.MaxLength) {
            throw "The visual tree tool did not advertise a bounded nullable $($field.Name)."
        }
    }
    $inspectAnnotations = $inspectTool[0]['annotations']
    $inspectInput = $inspectTool[0]['inputSchema']
    $inspectFields = @('attachmentId', 'elementHandle')
    Assert-ObjectFields $inspectInput['properties'] $inspectFields 'The element inspection tool input schema'
    if ($inspectAnnotations['readOnlyHint'] -ne $true -or $inspectAnnotations['destructiveHint'] -ne $false -or
        $inspectAnnotations['idempotentHint'] -ne $true -or $inspectAnnotations['openWorldHint'] -ne $false -or
        $inspectInput['type'] -cne 'object' -or $inspectInput['additionalProperties'] -ne $false -or
        @($inspectInput['required']).Count -ne 2 -or @($inspectFields | Where-Object { $inspectInput['required'] -cnotcontains $_ }).Count -ne 0 -or
        $inspectInput['properties']['attachmentId']['format'] -cne 'uuid' -or
        $inspectInput['properties']['elementHandle']['type'] -cne 'string' -or
        $inspectInput['properties']['elementHandle']['minLength'] -ne 1 -or $inspectInput['properties']['elementHandle']['maxLength'] -ne 128) {
        throw 'The element inspection tool did not advertise its read-only scope and bounded input.'
    }
    $propertyAnnotations = $propertyTool[0]['annotations']
    $propertyInput = $propertyTool[0]['inputSchema']
    $propertyFields = $propertyInput['properties']
    Assert-ObjectFields $propertyFields @('attachmentId', 'elementHandle', 'filter', 'pageSize') 'The property read tool input schema'
    if ($propertyAnnotations['readOnlyHint'] -ne $true -or $propertyAnnotations['destructiveHint'] -ne $false -or
        $propertyAnnotations['openWorldHint'] -ne $false -or $propertyInput['type'] -cne 'object' -or
        $propertyInput['additionalProperties'] -ne $false -or @($propertyInput['required']).Count -ne 2 -or
        @($inspectFields | Where-Object { $propertyInput['required'] -cnotcontains $_ }).Count -ne 0 -or
        $propertyFields['attachmentId']['format'] -cne 'uuid' -or
        $propertyFields['elementHandle']['type'] -cne 'string' -or $propertyFields['elementHandle']['maxLength'] -ne 128 -or
        @($propertyFields['filter']['type']).Count -ne 2 -or $propertyFields['filter']['type'] -cnotcontains 'string' -or
        $propertyFields['filter']['type'] -cnotcontains 'null' -or $propertyFields['filter']['minLength'] -ne 1 -or
        $propertyFields['filter']['maxLength'] -ne 64 -or $propertyFields['pageSize']['type'] -cne 'integer' -or
        $propertyFields['pageSize']['minimum'] -ne 1 -or $propertyFields['pageSize']['maximum'] -ne 32) {
        throw 'The property read tool did not advertise its read-only scope and bounded input.'
    }
    $setAnnotations = $setPropertyTool[0]['annotations']
    $setInput = $setPropertyTool[0]['inputSchema']
    $setFields = @('attachmentId', 'elementHandle', 'property', 'value', 'mode', 'requestId')
    Assert-ObjectFields $setInput['properties'] $setFields 'The property write tool input schema'
    if ($setAnnotations['readOnlyHint'] -ne $false -or $setAnnotations['destructiveHint'] -ne $true -or
        $setAnnotations['openWorldHint'] -ne $false -or $setInput['type'] -cne 'object' -or
        $setInput['additionalProperties'] -ne $false -or @($setInput['required']).Count -ne $setFields.Count -or
        @($setFields | Where-Object { $setInput['required'] -cnotcontains $_ }).Count -ne 0) {
        throw 'The property write tool did not advertise the expected annotations and required input.'
    }
    $invokeAnnotations = $invokeTool[0]['annotations']
    $invokeInput = $invokeTool[0]['inputSchema']
    $invokeFields = @('attachmentId', 'elementHandle', 'action', 'requestId')
    $invokeActions = @($invokeInput['properties']['action']['enum'])
    Assert-ObjectFields $invokeInput['properties'] $invokeFields 'The element action tool input schema'
    if ($invokeAnnotations['readOnlyHint'] -ne $false -or $invokeAnnotations['openWorldHint'] -ne $false -or
        $invokeInput['type'] -cne 'object' -or $invokeInput['additionalProperties'] -ne $false -or
        @($invokeInput['required']).Count -ne $invokeFields.Count -or
        @($invokeFields | Where-Object { $invokeInput['required'] -cnotcontains $_ }).Count -ne 0 -or
        $invokeActions.Count -ne 1 -or $invokeActions[0] -cne 'scroll_into_view') {
        throw 'The element action tool did not advertise a single bounded scroll action.'
    }
    Write-Host 'PASS MCP Host speaks MCP 2026-07-28 and exposes its discovery, inspection, property write and scroll tool catalog'

    $successId = ''
    $invalidId = ''
    $secondSuccessId = ''
    $empty = Invoke-ListProcesses 'No executable name matches' @{ query = $privateQuery } `
        -RequestId ([ref]$successId) -ClientName $privateClient
    if ($empty['items'].Count -ne 0 -or $null -ne $empty['nextCursor'] -or $empty['partial']) {
        throw 'A query with no matches must return a complete empty page.'
    }
    Invoke-ListProcesses 'Page size below the lower bound' @{ pageSize = 0 } 'INVALID_VALUE'
    Invoke-ListProcesses 'Page size above the upper bound' @{ pageSize = 101 } 'INVALID_VALUE'
    Invoke-ListProcesses 'Query above the length bound' @{ query = $privateQuery + ('x' * 129) } 'INVALID_VALUE' `
        -RequestId ([ref]$invalidId)
    Invoke-ListProcesses 'Unknown discovery cursor' @{ cursor = [Guid]::NewGuid().ToString('N') } 'STALE_HANDLE'
    $secondHeaders = $secondAuthorization + @{ 'Mcp-Session-Id' = $privateSession }
    [void](Invoke-ListProcesses 'Second credential with the same client metadata' @{ query = $privateQuery } `
        -RequestId ([ref]$secondSuccessId) -ClientName $privateClient -Headers $secondHeaders)
    $expectedAudit = @{
        $successId = @('Succeeded', $clientId)
        $invalidId = @('InvalidValue', $clientId)
        $secondSuccessId = @('Succeeded', $secondClientId)
    }
    Write-Host 'PASS list_processes enforces input bounds and returns structured results'

    if ($WpfFixturePath) {
        $titleMarker = 'Snoop-owned-window-' + [Guid]::NewGuid().ToString('N')
        $privateValues += $titleMarker
        $firstFixture = Start-WpfFixture "$titleMarker first"
        $secondFixture = Start-WpfFixture "$titleMarker second"
        $fixtureName = [System.IO.Path]::GetFileNameWithoutExtension($WpfFixturePath)
        $privateValues += @($fixtureName, $WpfFixturePath)
        $nameQuery = $fixtureName.ToUpperInvariant()

        $firstPage = Invoke-ListProcesses 'First page of real WPF targets' @{ query = $nameQuery; pageSize = 1 }
        if ($firstPage['items'].Count -ne 1 -or -not $firstPage['nextCursor'] -or -not $firstPage['partial']) {
            throw 'A page size of one must return one owned process and a continuation.'
        }
        $cursor = $firstPage['nextCursor']
        $crossClientId = ''
        $continuedId = ''
        Invoke-ListProcesses 'A different credential cannot resume the first client cursor' @{ cursor = $cursor } 'STALE_HANDLE' `
            -RequestId ([ref]$crossClientId) -ClientName $privateClient -Headers $secondHeaders
        Invoke-ListProcesses 'Cursor paired with a different query' @{ query = $titleMarker; cursor = $cursor } 'STALE_HANDLE'
        $secondPage = Invoke-ListProcesses 'Continuation of real WPF targets' @{
            pageSize = 2
            cursor = $cursor
        } -RequestId ([ref]$continuedId) -ClientName $privateClient
        if ($secondPage['items'].Count -ne 1 -or $null -ne $secondPage['nextCursor'] -or $secondPage['partial']) {
            throw 'The final page must contain the remaining owned process and no continuation.'
        }
        Invoke-ListProcesses 'Already consumed discovery cursor' @{ query = $nameQuery; cursor = $cursor } 'STALE_HANDLE'
        $expectedAudit.Add($crossClientId, @('StaleCursor', $secondClientId))
        $expectedAudit.Add($continuedId, @('Succeeded', $clientId))

        $items = @($firstPage['items'] + $secondPage['items'])
        foreach ($fixture in @($firstFixture, $secondFixture)) {
            $own = @($items | Where-Object { $_['pid'] -eq $fixture.Id })
            if ($own.Count -ne 1 -or $own[0]['name'] -ine $fixtureName -or $own[0]['architecture'] -ceq 'unknown') {
                throw 'Each owned WPF process must appear exactly once with its executable name and known architecture.'
            }
            $actualStart = Read-McpUtc $own[0]['processStartUtc'] 'Owned WPF process start time'
            if ($actualStart.ToFileTimeUtc() -ne $fixture.StartTime.ToUniversalTime().ToFileTimeUtc()) {
                throw 'The process summary did not preserve the owned process creation FILETIME.'
            }
        }
        $titleQuery = Invoke-ListProcesses 'Window title is excluded from executable search' @{ query = $titleMarker }
        if ($titleQuery['items'].Count -ne 0) { throw 'Window titles must not be discoverable through the process query.' }
        Write-Host 'PASS list_processes scopes continuation to the authenticated client and redacts window metadata'
    }

    for ($i = 2; $i -lt 16; $i++) {
        $extraClientId = [Guid]::NewGuid().ToString('N')
        $extraToken = New-McpToken
        $privateValues += $extraToken
        Assert-McpClientCommand $instance "ADD1`t$extraClientId`t$extraToken" $extraClientId 'Added'
    }
    $overflowId = [Guid]::NewGuid().ToString('N')
    $overflowToken = New-McpToken
    $privateValues += $overflowToken
    Assert-McpClientCommand $instance "ADD1`t$overflowId`t$overflowToken" $overflowId 'Rejected'
    Invoke-McpRequest 'A seventeenth credential has no access' 401 -Headers @{ Authorization = "Bearer $overflowToken" }
    # The valid command still has to remove an active client after the malformed line.
    Write-McpControlLine $instance "REMOVE1`t$clientId`textra"
    Assert-McpClientCommand $instance "REMOVE1`t$clientId" $clientId 'Removed'
    Invoke-McpRequest 'Revoked credential' 401 -Headers $authorization
    [void](Invoke-McpRequest 'Second credential after revoking the first' 200 -Headers $secondAuthorization)
    Assert-McpClientCommand $instance "ADD1`t$overflowId`t$overflowToken" $overflowId 'Added'
    Write-Host 'PASS MCP Host limits active registrations and revokes one client without disrupting other clients'

    $instance.Process.StandardInput.Close()
    Assert-McpHostExited $instance $privateValues
    if ($instance.Process.ExitCode -ne 0) { throw 'MCP Host did not stop cleanly after stdin closed.' }
    Assert-McpAudit $instance $expectedAudit
    Write-Host 'PASS MCP Host correlates redacted discovery audit with each authenticated client'
    $instance.Process.Dispose()
    $instance = $null
    if (@(Get-McpListeners $port).Count -ne 0) { throw 'MCP Host retained its listener after exiting.' }
    Write-Host 'PASS MCP Host exits and releases the port when its launcher closes stdin'

    $instance = Start-McpHost $port 'CONTROL1'
    Assert-StartupStatus $instance 'READY'
    Invoke-McpRequest 'Previous active credential after restart' 401 -Headers $secondAuthorization
    $replacementToken = New-McpToken
    $privateValues += $replacementToken
    Assert-McpClientCommand $instance "ADD1`t$secondClientId`t$replacementToken" $secondClientId 'Added'
    Invoke-McpRequest 'Previous active credential after registering a replacement' 401 -Headers $secondAuthorization
    $replacementAuthorization = @{ Authorization = "Bearer $replacementToken" }
    [void](Invoke-McpRequest 'New credential after restart' 200 -Headers $replacementAuthorization)

    $restartAudit = @{}
    if ($WpfFixturePath) {
        $freshToken = New-McpToken
        $reissuedToken = New-McpToken
        $privateValues += @($freshToken, $reissuedToken)
        Assert-McpClientCommand $instance "ADD1`t$clientId`t$freshToken" $clientId 'Added'
        $freshAuthorization = @{ Authorization = "Bearer $freshToken" }
        $page = Invoke-ListProcesses 'First page before re-pairing a client' @{ query = $nameQuery; pageSize = 1 } `
            -Headers $freshAuthorization
        $oldCursor = $page['nextCursor']
        if (-not $oldCursor) { throw 'The original credential did not receive a discovery cursor.' }

        Assert-McpClientCommand $instance "REMOVE1`t$clientId" $clientId 'Removed'
        Assert-McpClientCommand $instance "ADD1`t$clientId`t$reissuedToken" $clientId 'Added'
        $reissuedAuthorization = @{ Authorization = "Bearer $reissuedToken" }
        Invoke-ListProcesses 'Re-pairing a client invalidates its prior cursor' @{ cursor = $oldCursor } 'STALE_HANDLE' `
            -Headers $reissuedAuthorization
        Invoke-McpRequest 'Prior credential after re-pairing the same client ID' 401 -Headers $freshAuthorization
        Write-Host 'PASS re-pairing a client ID invalidates its previous credential and discovery cursor'

        $privateRequestId = 'audit-attach-' + [Guid]::NewGuid().ToString('N')
        $privateValues += $privateRequestId
        Test-McpAttachConsent $instance $firstFixture $clientId $reissuedAuthorization $secondClientId `
            $replacementAuthorization $privateRequestId $restartAudit

        $targetPid = $secondFixture.Id
        $targetStart = $secondFixture.StartTime.ToUniversalTime()
        $targetExit = Invoke-McpRequest 'Target exits before approval' 200 -RpcMethod 'tools/call' -ToolName 'request_attach' `
            -Headers $replacementAuthorization -ToolArguments @{
                processId = $targetPid
                processStartUtc = $targetStart.ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
                requestId = $privateRequestId
            } -Begin
        $targetExitId = Read-AttachPrompt $instance $secondClientId $targetPid $targetStart
        $secondFixture.Kill()
        if (-not $secondFixture.WaitForExit(5000)) { throw 'The owned WPF target did not exit.' }
        $secondFixture.Dispose()
        $secondFixture = $null
        Write-McpControlLine $instance "ATTACH_RESULT1`t$targetExitId`tApproved"
        $exited = Complete-McpRequest $targetExit 'Target exits before approval' 200
        [void](Assert-ToolError $exited 'Target exits before approval' 'TARGET_EXITED' -ExpectedCorrelation $targetExitId)
        Assert-AttachCancellation $instance $targetExitId
        $restartAudit.Add($targetExitId, @('TargetExited', $secondClientId, 'RequestAttach'))
        Write-Host 'PASS MCP Host cancels an approval when its WPF process exits before launch'
    }

    $treeAttachment = [Guid]::NewGuid().ToString('D')
    $treeRoot = 'audit-tree-root-' + [Guid]::NewGuid().ToString('N')
    $treeCursor = 'audit-tree-cursor-' + [Guid]::NewGuid().ToString('N')
    $privateValues += @($treeAttachment, $treeRoot, $treeCursor)
    Test-VisualTreeRead $replacementAuthorization $secondClientId $restartAudit $treeAttachment $treeRoot $treeCursor
    # Each group fits into one HTTP rate-limit bucket.
    Start-Sleep -Milliseconds 1100
    $elementHandle = 'audit-element-' + [Guid]::NewGuid().ToString('N')
    $privateValues += $elementHandle
    Test-ElementInspection $replacementAuthorization $secondClientId $restartAudit $treeAttachment $elementHandle
    Start-Sleep -Milliseconds 1100
    $privatePropertyFilter = 'audit_property_' + [Guid]::NewGuid().ToString('N')
    $privateValues += $privatePropertyFilter
    Test-PropertyRead $replacementAuthorization $secondClientId $restartAudit $treeAttachment $elementHandle $privatePropertyFilter
    $instance.Process.StandardInput.Close()
    Assert-McpHostExited $instance $privateValues
    if ($instance.Process.ExitCode -ne 0) { throw 'Restarted MCP Host did not stop cleanly after stdin closed.' }
    Assert-McpAudit $instance $restartAudit
    Write-Host 'PASS get_visual_tree requires a live attachment, rejects invalid input, and correlates redacted audit'
    Write-Host 'PASS inspect_element requires a live attachment, rejects invalid input, and correlates redacted audit'
    Write-Host 'PASS get_properties requires a live attachment, rejects invalid input, and correlates redacted audit'
    Write-Host 'PASS MCP Host invalidates every prior credential after restart'
    $instance.Process.Dispose()
    $instance = $null

    $instance = Start-McpHost $port 'CONTROL1'
    Assert-StartupStatus $instance 'READY'
    Assert-McpClientCommand $instance "ADD1`t$clientId`t$token" $clientId 'Added'
    Test-WritePolicy $instance $clientId $token
    Write-Host 'PASS set_property and invoke_element enforce read-only mode, validate requests for review, and record correlated redacted audit'
} finally {
    if ($null -ne $secondFixture) { Remove-SmokeProcess $secondFixture }
    if ($null -ne $firstFixture) { Remove-SmokeProcess $firstFixture }
    if ($null -ne $instance) { Remove-SmokeProcess $instance.Process }
    if ($null -ne $reservation) { $reservation.Stop() }
    if ($null -ne $extraReservation) { $extraReservation.Stop() }
    $client.Dispose()
}
