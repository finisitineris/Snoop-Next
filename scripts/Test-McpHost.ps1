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

function Start-McpHost([int]$ListenPort, [string]$StartupToken, [int]$ExtraConfiguredPort = 0,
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
        if ($StartupToken) {
            $process.StandardInput.WriteLine($StartupToken)
            $process.StandardInput.Flush()
        } elseif (-not $KeepInputOpen) {
            $process.StandardInput.Close()
        }
        return @{ Process = $process; Stderr = $stderr }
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
    # Drain the pipe while the Host is running. Its audit output is asynchronous.
    $Instance['RemainingOutput'] = $Instance.Process.StandardOutput.ReadToEndAsync()
}

function Assert-McpHostExited($Instance, [string]$TokenToCheck = '') {
    if (-not $Instance.Process.WaitForExit(10000)) { throw 'MCP Host did not exit within 10 seconds.' }
    if (-not $Instance.Stderr.Wait(1000)) { throw 'MCP Host did not close stderr.' }
    if (-not $Instance.RemainingOutput.Wait(1000)) { throw 'MCP Host did not close stdout.' }
    $remainingOutput = $Instance.RemainingOutput.Result
    if ($TokenToCheck -and ($remainingOutput.Contains($TokenToCheck) -or $Instance.Stderr.Result.Contains($TokenToCheck))) {
        throw 'MCP Host logged its bearer credential.'
    }
}

function Assert-McpAudit($Instance, [string]$SuccessId, [string]$InvalidId, [string[]]$PrivateValues) {
    $stdout = $Instance.RemainingOutput.Result
    foreach ($privateValue in $PrivateValues) {
        if ($stdout.Contains($privateValue) -or $Instance.Stderr.Result.Contains($privateValue)) {
            throw 'MCP Host audit exposed private request or process metadata.'
        }
    }

    $records = @{}
    $hasDenial = $false
    $reader = [System.IO.StringReader]::new($stdout)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            $fields = $line -csplit '\t'
            if ($fields.Count -ne 5 -or $fields[0] -cne 'AUDIT1' -or
                $fields[2] -cnotin @('Request', 'ListProcesses') -or
                $fields[3] -cnotin @('Succeeded', 'Denied', 'InvalidValue', 'StaleCursor', 'RateLimited', 'InspectorError', 'Cancelled') -or
                $fields[4] -cnotmatch '\A[0-9a-f]{32}\z') {
                throw 'MCP Host emitted an invalid audit record.'
            }
            $timestamp = [DateTimeOffset]::MinValue
            $utcStyles = [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal
            if (-not [DateTimeOffset]::TryParseExact($fields[1], "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                    [System.Globalization.CultureInfo]::InvariantCulture, $utcStyles, [ref]$timestamp)) {
                throw 'MCP Host emitted an invalid audit timestamp.'
            }
            if ($fields[2] -ceq 'Request' -and $fields[3] -ceq 'Denied') { $hasDenial = $true }
            if ($fields[2] -ceq 'ListProcesses') {
                if ($records.ContainsKey($fields[4])) { throw 'MCP Host audited a tool call more than once.' }
                $records.Add($fields[4], $fields[3])
            }
        }
    } finally {
        $reader.Dispose()
    }

    if (-not $hasDenial) { throw 'MCP Host did not audit an unauthenticated request.' }
    if ($records[$SuccessId] -cne 'Succeeded' -or $records[$InvalidId] -cne 'InvalidValue') {
        throw 'MCP Host did not correlate successful and invalid discovery calls with their audit outcomes.'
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
        [switch]$ReadRpcError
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

        $response = $client.Send($request)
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
        $request.Dispose()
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
                              [ref]$RequestId, [string]$ClientName = 'Snoop.McpHost.Smoke') {
    $parameters = @{
        Scenario = $Scenario
        ExpectedStatus = 200
        RpcMethod = 'tools/call'
        Headers = $authorization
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
$client.Timeout = [TimeSpan]::FromSeconds(10)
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

    $invalidStartups = @(
        @{ Token = ''; KeepInputOpen = $false }
        @{ Token = 'invalid-token'; KeepInputOpen = $false }
        @{ Token = ''; KeepInputOpen = $true }
    )
    foreach ($invalidStartup in $invalidStartups) {
        $instance = Start-McpHost $port $invalidStartup.Token -KeepInputOpen:$invalidStartup.KeepInputOpen
        Assert-StartupStatus $instance 'START_FAILED'
        Assert-McpHostExited $instance $invalidStartup.Token
        $instance.Process.Dispose()
        $instance = $null
        if (@(Get-McpListeners $port).Count -ne 0) { throw 'Rejected startup left a listener running.' }
    }
    Write-Host 'PASS MCP Host refuses to start without a valid credential'

    $token = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
    $reservation = New-LoopbackListener $port
    # .NET Framework redirects stdin using the launcher's console encoding, which can emit a BOM.
    $instance = Start-McpHost $port $token -IncludeInputPreamble
    Assert-StartupStatus $instance 'PORT_IN_USE'
    Assert-McpHostExited $instance $token
    $instance.Process.Dispose()
    $instance = $null
    $reservation.Stop()
    $reservation = $null

    $extraReservation.Stop()
    $extraReservation = $null
    $instance = Start-McpHost $port $token $extraPort -IncludeInputPreamble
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
    $privateValues = @($privateQuery, $privateClient, $privateSession)
    $authorization = @{ Authorization = "Bearer $token" }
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
    $toolList = Invoke-McpRequest 'Read-only tool catalog' 200 -RpcMethod 'tools/list' -Headers $authorization
    $tools = @($toolList['result']['tools'])
    if ($toolList['id'] -ne 1 -or $tools.Count -ne 1 -or $tools[0]['name'] -cne 'list_processes') {
        throw 'The MCP Host must register exactly the list_processes tool.'
    }
    $tool = $tools[0]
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
    Write-Host 'PASS MCP Host speaks MCP 2026-07-28 and exposes list_processes'

    $successId = ''
    $invalidId = ''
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
        Invoke-ListProcesses 'Cursor paired with a different query' @{ query = $titleMarker; cursor = $cursor } 'STALE_HANDLE'
        $secondPage = Invoke-ListProcesses 'Continuation of real WPF targets' @{
            pageSize = 2
            cursor = $cursor
        }
        if ($secondPage['items'].Count -ne 1 -or $null -ne $secondPage['nextCursor'] -or $secondPage['partial']) {
            throw 'The final page must contain the remaining owned process and no continuation.'
        }
        Invoke-ListProcesses 'Already consumed discovery cursor' @{ query = $nameQuery; cursor = $cursor } 'STALE_HANDLE'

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
        Write-Host 'PASS list_processes pages over owned WPF windows without exposing titles, paths, or arguments'
    }

    $instance.Process.StandardInput.Close()
    Assert-McpHostExited $instance $token
    if ($instance.Process.ExitCode -ne 0) { throw 'MCP Host did not stop cleanly after stdin closed.' }
    Assert-McpAudit $instance $successId $invalidId $privateValues
    Write-Host 'PASS MCP Host emits correlated, redacted audit records for allowed, invalid, and denied requests'
    $instance.Process.Dispose()
    $instance = $null
    if (@(Get-McpListeners $port).Count -ne 0) { throw 'MCP Host retained its listener after exiting.' }
    Write-Host 'PASS MCP Host exits and releases the port when its launcher closes stdin'
} finally {
    if ($null -ne $secondFixture) { Remove-SmokeProcess $secondFixture }
    if ($null -ne $firstFixture) { Remove-SmokeProcess $firstFixture }
    if ($null -ne $instance) { Remove-SmokeProcess $instance.Process }
    if ($null -ne $reservation) { $reservation.Stop() }
    if ($null -ne $extraReservation) { $extraReservation.Stop() }
    $client.Dispose()
}
