#Requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$HostPath,
    [Parameter(Mandatory)][string]$WorkerPath,
    [Parameter(Mandatory)][string]$FixturePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or ![Environment]::UserInteractive) {
    throw 'Run this smoke test in an interactive Windows desktop session.'
}

function Assert-Condition($Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Start-Child([string]$Executable, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($info)
}

function Read-BrokerReply($Broker, [string]$Expected) {
    $pending = $Broker.StandardOutput.ReadLineAsync()
    Assert-Condition ($pending.Wait(14000)) "Timed out waiting for $Expected."
    Assert-Condition ($pending.Result -and $pending.Result.StartsWith('{')) "Expected a broker reply for $Expected, received '$($pending.Result)'."
    return $pending.Result | ConvertFrom-Json -AsHashtable
}

function Invoke-Broker($Broker, [string]$Operation, [string]$ElementId, [string]$Cursor, [string]$Value, [string]$ExpectedActionState) {
    $request = @{ Operation = $Operation }
    if ($ElementId) { $request.ElementId = $ElementId }
    if ($Cursor) { $request.Cursor = $Cursor }
    if ($PSBoundParameters.ContainsKey('Value')) { $request.Value = $Value }
    if ($ExpectedActionState) { $request.ExpectedActionState = $ExpectedActionState }
    $Broker.StandardInput.WriteLine(($request | ConvertTo-Json -Compress))
    return Read-BrokerReply $Broker $Operation
}

function Find-Worker($Broker) {
    $workers = @(Get-Process -Name 'Snoop.Uia.Worker' -ErrorAction SilentlyContinue | Where-Object { $_.Parent?.Id -eq $Broker.Id })
    Assert-Condition ($workers.Count -eq 1) 'Expected one Worker owned by the broker.'
    return $workers[0]
}

function Suspend-OwnedWorker($Worker) {
    if (!('SnoopBrokerTest.OwnedThread' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SnoopBrokerTest
{
    public static class OwnedThread
    {
        public static void Suspend(int id)
        {
            using (var thread = OpenThread(0x0002, false, id))
            {
                if (thread.IsInvalid || SuspendThread(thread) == uint.MaxValue)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != 87) // An ephemeral provider thread may have already exited.
                        throw new Win32Exception(error);
                }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeWaitHandle OpenThread(uint access, bool inherit, int id);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SuspendThread(SafeWaitHandle thread);
    }
}
'@
    }

    foreach ($thread in $Worker.Threads) { [SnoopBrokerTest.OwnedThread]::Suspend($thread.Id) }
}

function Stop-OwnedChild($Process) {
    if ($null -eq $Process) { return }
    try {
        if (!$Process.HasExited) { $Process.Kill(); [void]$Process.WaitForExit(5000) }
    } finally { $Process.Dispose() }
}

$working = Join-Path ([IO.Path]::GetTempPath()) "snoop-uia-desktop-$([Guid]::NewGuid().ToString('N'))"
$readyPath = Join-Path $working 'ready.json'
$statePath = Join-Path $working 'state.json'
$fixture = $broker = $invalid = $timeoutBroker = $eofBroker = $exitBroker = $null
$worker = $replacement = $timeoutWorker = $eofWorker = $exitWorker = $null
$hostExecutable = (Resolve-Path -LiteralPath $HostPath).ProviderPath
$workerExecutable = (Resolve-Path -LiteralPath $WorkerPath).ProviderPath
$fixtureExecutable = (Resolve-Path -LiteralPath $FixturePath).ProviderPath
try {
    [void][IO.Directory]::CreateDirectory($working)
    $fixture = Start-Child $fixtureExecutable @('--ready-file', $readyPath, '--state-file', $statePath, '--snapshot-marker', 'desktop broker')
    $fixture.StandardInput.WriteLine('START1')
    $startupTimeoutSeconds = 20
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $readyPath) -and $deadline.Elapsed.TotalSeconds -lt $startupTimeoutSeconds -and !$fixture.HasExited) {
        Start-Sleep -Milliseconds 50
    }

    if (!(Test-Path -LiteralPath $readyPath)) {
        $fixtureStatus = if ($fixture.HasExited) { "exited with code $($fixture.ExitCode)" } else { "was still running after $startupTimeoutSeconds seconds" }
        throw "WinForms fixture $fixtureStatus before publishing its window."
    }
    $ready = Get-Content -LiteralPath $readyPath -Raw | ConvertFrom-Json -AsHashtable
    $creationTime = $fixture.StartTime.ToUniversalTime().ToFileTimeUtc()
    $arguments = @('--uia-desktop', [string]$ready.windowHandle, [string]$fixture.Id, [string]$creationTime, $workerExecutable)

    $broker = Start-Child $hostExecutable $arguments
    $open = Read-BrokerReply $broker 'the selected window root'
    Assert-Condition (!$open.Error -and $open.Element.ElementId -and $open.Element.Name -ceq $ready.title) 'Broker did not open the selected window.'
    $worker = Find-Worker $broker

    $nodes = [Collections.Generic.List[object]]::new()
    $cursor = $null
    do {
        $page = Invoke-Broker $broker 'tree' $open.Element.ElementId $cursor
        Assert-Condition (!$page.Error -and @($page.Nodes).Count -le 50) 'Broker returned an invalid child page.'
        $nodes.AddRange([object[]]$page.Nodes)
        $cursor = $page.NextCursor
    } while ($cursor -and $nodes.Count -lt 250)
    Assert-Condition (!$cursor -and $nodes.Count -gt 50 -and !$nodes.Where({$_.Depth -ne 1 -or $_.ParentId -cne $open.Element.ElementId})) 'Tree did not page direct children.'
    $invoke = @($nodes | Where-Object Name -CEQ 'Snoop UIA Invoke')[0]
    $toggle = @($nodes | Where-Object Name -CEQ 'Snoop UIA Toggle')[0]
    $value = @($nodes | Where-Object Name -CEQ 'Snoop UIA Value')[0]
    Assert-Condition ($value.Patterns -ccontains 'Value' -and $value.Patterns -cnotcontains 'Text') 'The tree did not use the lightweight pattern list.'
    Assert-Condition ($null -eq $value['Value'] -and $null -eq $value['IsReadOnly'] -and $null -eq $toggle['ToggleState']) 'Tree pages exposed pattern values.'
    $detail = Invoke-Broker $broker 'inspect' $value.ElementId
    Assert-Condition (!$detail.Error -and $detail.Element['Value'] -ceq 'initial' -and $detail.Element['IsReadOnly'] -eq $false) 'Broker did not return the editable value and read-only state.'
    Assert-Condition ($detail.Element.Patterns -ccontains 'Text') 'Element details omitted the supported Text pattern.'
    $valueState = $detail.Element['SetValueActionState']
    $detail = Invoke-Broker $broker 'inspect' $toggle.ElementId
    Assert-Condition (!$detail.Error -and $detail.Element.ToggleState -ceq 'Off') 'Broker did not return the initial toggle state.'
    $toggleState = $detail.Element['ToggleActionState']
    $invokeState = (Invoke-Broker $broker 'inspect' $invoke.ElementId).Element['InvokeActionState']
    Assert-Condition ((Invoke-Broker $broker 'prepare' $invoke.ElementId).Error -ceq 'INVALID_VALUE') 'Broker exposed the Worker preparation protocol.'
    Assert-Condition ((Invoke-Broker $broker 'invoke' $invoke.ElementId -Value 'unexpected').Error -ceq 'INVALID_VALUE') 'Broker accepted an unexpected action value.'
    foreach ($action in @(
        (Invoke-Broker $broker 'invoke' $invoke.ElementId -ExpectedActionState $invokeState),
        (Invoke-Broker $broker 'set_value' $value.ElementId -Value 'broker updated' -ExpectedActionState $valueState),
        (Invoke-Broker $broker 'toggle' $toggle.ElementId -ExpectedActionState $toggleState)
    )) {
        Assert-Condition (!$action.Error -and $action.ActionApplied -eq $true) "Broker did not confirm the action: $($action.Error)."
    }
    $deadline.Restart()
    do {
        $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable
        if ($state.invokeCount -eq 1 -and $state.value -ceq 'broker updated' -and $state.toggleState) { break }
        Start-Sleep -Milliseconds 50
    } while ($deadline.Elapsed.TotalSeconds -lt 5)
    Assert-Condition ($state.invokeCount -eq 1 -and $state.value -ceq 'broker updated' -and $state.toggleState) 'The fixture did not receive exactly one Invoke, SetValue and Toggle.'
    Assert-Condition ((Invoke-Broker $broker 'inspect' $value.ElementId).Element.Value -ceq 'broker updated') 'Inspect did not return the current value after SetValue.'
    Assert-Condition ((Invoke-Broker $broker 'inspect' $toggle.ElementId).Element.ToggleState -ceq 'On') 'Inspect did not return the current toggle state after Toggle.'
    $staleToggle = Invoke-Broker $broker 'toggle' $toggle.ElementId -ExpectedActionState $toggleState
    Assert-Condition ($staleToggle.Error -ceq 'TARGET_CHANGED' -and $staleToggle.ActionApplied -eq $false) 'The broker accepted a Toggle based on the old displayed state.'
    Assert-Condition ((Invoke-Broker $broker 'inspect' $toggle.ElementId).Element.ToggleState -ceq 'On') 'The outdated Toggle changed the target state.'
    Assert-Condition ((Invoke-Broker $broker 'invoke' $invoke.ElementId).Error -ceq 'INVALID_VALUE') 'The broker accepted an action with no inspected state.'

    $refreshed = Invoke-Broker $broker 'refresh'
    Assert-Condition (!$refreshed.Error -and $refreshed.Element.ElementId -cne $open.Element.ElementId) 'Refresh did not issue a new root.'
    Assert-Condition ($worker.WaitForExit(5000)) 'Refresh left the old Worker running.'
    $replacement = Find-Worker $broker
    Assert-Condition ((Invoke-Broker $broker 'inspect' $value.ElementId).Error -ceq 'STALE_HANDLE') 'Refresh still accepts an old handle.'
    Assert-Condition ((Invoke-Broker $broker 'invoke' $invoke.ElementId -ExpectedActionState $invokeState).Error -ceq 'STALE_HANDLE') 'Refresh still accepts an action against an old handle.'
    $broker.StandardInput.Close()
    Assert-Condition ($broker.WaitForExit(5000) -and $broker.ExitCode -eq 0 -and $replacement.WaitForExit(5000) -and !$fixture.HasExited) 'Broker EOF did not release its Worker and preserve the fixture.'
    Write-Host 'PASS desktop broker metadata, actions, changed-state and stale-handle rejection, refresh and EOF cleanup'

    foreach ($field in @(2, 3)) {
        $badArguments = $arguments.Clone()
        $badArguments[$field] = [string]([long]$badArguments[$field] + 1)
        $invalid = Start-Child $hostExecutable $badArguments
        $failure = Read-BrokerReply $invalid 'target mismatch'
        Assert-Condition ($failure.Error -ceq 'TARGET_NOT_ATTACHED' -and $invalid.WaitForExit(5000)) 'Broker accepted a mismatched process identity.'
        Stop-OwnedChild $invalid
        $invalid = $null
    }
    Write-Host 'PASS desktop broker rejects incorrect PID and creation time'

    $timeoutBroker = Start-Child $hostExecutable $arguments
    $open = Read-BrokerReply $timeoutBroker 'the selected window root before timeout'
    Assert-Condition (!$open.Error -and $open.Element.ElementId) 'Broker did not open before the timeout check.'
    $timeoutWorker = Find-Worker $timeoutBroker
    Suspend-OwnedWorker $timeoutWorker
    $timeoutReply = Invoke-Broker $timeoutBroker 'inspect' $open.Element.ElementId
    Assert-Condition ($timeoutReply.Error -ceq 'TIMEOUT' -and $timeoutBroker.WaitForExit(5000) -and $timeoutWorker.WaitForExit(5000) -and !$fixture.HasExited) 'A blocked Worker did not time out and release the selected target.'
    Write-Host 'PASS desktop broker times out a blocked read, releases its Worker and preserves the fixture'

    $eofBroker = Start-Child $hostExecutable $arguments
    $open = Read-BrokerReply $eofBroker 'the selected window root before EOF'
    Assert-Condition (!$open.Error -and $open.Element.ElementId) 'Broker did not open before the concurrent EOF check.'
    $eofWorker = Find-Worker $eofBroker
    Suspend-OwnedWorker $eofWorker
    $eofBroker.StandardInput.WriteLine((@{ Operation = 'inspect'; ElementId = $open.Element.ElementId } | ConvertTo-Json -Compress))
    Start-Sleep -Milliseconds 100
    $eofBroker.StandardInput.Close()
    Assert-Condition ($eofBroker.WaitForExit(3500) -and $eofBroker.ExitCode -eq 0 -and $eofWorker.WaitForExit(3500) -and !$fixture.HasExited) 'Broker EOF did not cancel a blocked read and release its Worker.'
    Write-Host 'PASS desktop broker EOF cancels a blocked read before its deadline'

    $exitBroker = Start-Child $hostExecutable $arguments
    $open = Read-BrokerReply $exitBroker 'the selected window root before exit'
    Assert-Condition (!$open.Error -and $open.Element.ElementId) 'Broker did not open before the target-exit check.'
    $exitWorker = Find-Worker $exitBroker
    $fixture.Kill()
    $failure = Read-BrokerReply $exitBroker 'target exit'
    Assert-Condition ($failure.Error -ceq 'TARGET_EXITED' -and $exitBroker.WaitForExit(5000) -and $exitWorker.WaitForExit(5000)) 'Target exit did not disconnect the broker and release the Worker.'
    Write-Host 'PASS desktop broker disconnects while idle after target exit'
} finally {
    foreach ($process in @($invalid, $broker, $timeoutBroker, $eofBroker, $exitBroker, $worker, $replacement, $timeoutWorker, $eofWorker, $exitWorker, $fixture)) {
        Stop-OwnedChild $process
    }
    $resolvedTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $resolvedWorking = [IO.Path]::GetFullPath($working)
    if ([IO.Path]::GetDirectoryName($resolvedWorking) -eq $resolvedTemp -and (Test-Path -LiteralPath $resolvedWorking)) {
        Remove-Item -LiteralPath $resolvedWorking -Recurse -Force
    }
}
