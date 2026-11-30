#Requires -Version 7.2

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$HostPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $HostPath -PathType Leaf)) {
    throw "MCP Host executable is missing: $HostPath"
}
$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$protocolVersion = '2026-07-28'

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
        if ($started) { Remove-McpHost $process } else { $process.Dispose() }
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

function Assert-McpHostExited($Instance, [string]$TokenToCheck = '') {
    if (-not $Instance.Process.WaitForExit(10000)) { throw 'MCP Host did not exit within 10 seconds.' }
    if (-not $Instance.Stderr.Wait(1000)) { throw 'MCP Host did not close stderr.' }
    $remainingOutput = $Instance.Process.StandardOutput.ReadToEnd()
    if ($TokenToCheck -and ($remainingOutput.Contains($TokenToCheck) -or $Instance.Stderr.Result.Contains($TokenToCheck))) {
        throw 'MCP Host logged its bearer credential.'
    }
}

function Remove-McpHost([System.Diagnostics.Process]$Process) {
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

function Invoke-McpRequest {
    param(
        [string]$Scenario,
        [int]$ExpectedStatus,
        [string]$RpcMethod = 'server/discover',
        [string]$UriPath = '/mcp',
        [System.Net.Http.HttpMethod]$HttpMethod = [System.Net.Http.HttpMethod]::Post,
        [hashtable]$Headers = @{},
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
            $message = @{
                jsonrpc = '2.0'
                id = 1
                method = $RpcMethod
                params = @{
                    _meta = @{
                        'io.modelcontextprotocol/protocolVersion' = $protocolVersion
                        'io.modelcontextprotocol/clientInfo' = @{ name = 'Snoop.McpHost.Smoke'; version = '1.0' }
                        'io.modelcontextprotocol/clientCapabilities' = @{}
                    }
                }
            } | ConvertTo-Json -Compress -Depth 6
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
                'application/json' { return ConvertFrom-Json -InputObject $body -AsHashtable }
                'text/event-stream' {
                    foreach ($event in ($body -split '\r?\n\r?\n')) {
                        $data = ($event -split '\r?\n' | Where-Object { $_.StartsWith('data:') } |
                            ForEach-Object { $_.Substring(5).TrimStart(' ') }) -join "`n"
                        if ($data) {
                            $reply = ConvertFrom-Json -InputObject $data -AsHashtable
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

$handler = [System.Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(10)
$reservation = $null
$extraReservation = $null
$instance = $null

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

    $authorization = @{ Authorization = "Bearer $token" }
    Invoke-McpRequest 'Missing credential with a session ID' 401 -Headers @{ 'Mcp-Session-Id' = 'untrusted-session' }
    Invoke-McpRequest 'Wrong credential' 401 -Headers @{ Authorization = "Bearer $('0' * 64)" }
    Invoke-McpRequest 'Malformed credential' 401 -Headers @{ Authorization = "Basic $token" }
    Invoke-McpRequest 'Duplicate credentials' 401 -Headers @{ Authorization = @("Bearer $token", "Bearer $token") }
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
        $null -ne $discovery['result']['capabilities']['tools']) {
        throw 'Discovery did not expose the expected protocol, host identity and capability set.'
    }
    $toolList = Invoke-McpRequest 'Unavailable tool catalog' 404 -RpcMethod 'tools/list' -Headers $authorization -ReadRpcError
    if ($toolList['id'] -ne 1 -or $toolList['error']['code'] -ne -32601) {
        throw 'The lifecycle-only MCP Host must reject tools/list.'
    }
    Write-Host 'PASS MCP Host speaks MCP 2026-07-28 and exposes no tools'

    $instance.Process.StandardInput.Close()
    Assert-McpHostExited $instance $token
    if ($instance.Process.ExitCode -ne 0) { throw 'MCP Host did not stop cleanly after stdin closed.' }
    $instance.Process.Dispose()
    $instance = $null
    if (@(Get-McpListeners $port).Count -ne 0) { throw 'MCP Host retained its listener after exiting.' }
    Write-Host 'PASS MCP Host exits and releases the port when its launcher closes stdin'
} finally {
    if ($null -ne $instance) { Remove-McpHost $instance.Process }
    if ($null -ne $reservation) { $reservation.Stop() }
    if ($null -ne $extraReservation) { $extraReservation.Stop() }
    $client.Dispose()
}
