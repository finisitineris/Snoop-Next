[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $MsiPath,
    [string] $PortableZipPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$invokeMethod = [System.Reflection.BindingFlags]::InvokeMethod
$getProperty = [System.Reflection.BindingFlags]::GetProperty

function Read-MsiRows($Database, [string] $Query, [string[]] $Columns) {
    $view = $Database.GetType().InvokeMember('OpenView', $invokeMethod, $null, $Database, @($Query))
    try {
        $null = $view.GetType().InvokeMember('Execute', $invokeMethod, $null, $view, $null)
        while ($null -ne ($record = $view.GetType().InvokeMember('Fetch', $invokeMethod, $null, $view, $null))) {
            try {
                $row = @{}
                for ($i = 0; $i -lt $Columns.Length; $i++) {
                    $row[$Columns[$i]] = $record.GetType().InvokeMember('StringData', $getProperty, $null, $record, @([int] ($i + 1)))
                }
                [pscustomobject] $row
            }
            finally {
                $null = [System.Runtime.InteropServices.Marshal]::ReleaseComObject($record)
            }
        }
    }
    finally {
        $null = [System.Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

function Get-InstallRelativePath($File, [hashtable] $Directories) {
    $parts = [System.Collections.Generic.List[string]]::new()
    $parts.Add(($File.FileName -split '\|')[-1])
    $directoryId = $File.DirectoryId
    while ($directoryId -and $directoryId -ne 'INSTALLDIR') {
        if (!$Directories.ContainsKey($directoryId) -or $parts.Count -gt $Directories.Count) {
            throw "Invalid MSI directory chain for '$($File.FileName)' at '$directoryId'."
        }
        $directory = $Directories[$directoryId]
        # DefaultDir can encode short|long:source. Only target names are installed.
        $targetName = (($directory.DefaultDir -split ':', 2)[0] -split '\|')[-1]
        $parts.Insert(0, $targetName)
        $directoryId = $directory.Parent
    }
    if ($directoryId -eq 'INSTALLDIR') {
        ($parts | Where-Object { $_ -ne '.' }) -join '/'
    }
}

$msi = Get-Item -LiteralPath $MsiPath
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $null
try {
    # Open the generated MSI database read-only. This does not run the installer.
    $database = $installer.GetType().InvokeMember('OpenDatabase', $invokeMethod, $null, $installer, @($msi.FullName, 0))
    $directories = @{}
    foreach ($directory in (Read-MsiRows $database 'SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`' @('Id', 'Parent', 'DefaultDir'))) {
        $directories[$directory.Id] = $directory
    }
    $fileQuery = 'SELECT `File`.`FileName`, `Component`.`Directory_` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component`'
    $actualPaths = @(foreach ($file in (Read-MsiRows $database $fileQuery @('FileName', 'DirectoryId'))) {
        Get-InstallRelativePath $file $directories
    })
}
finally {
    if ($null -ne $database) {
        $null = [System.Runtime.InteropServices.Marshal]::ReleaseComObject($database)
    }
    $null = [System.Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}

$hostLocalization = @(
    'Snoop.Next.Localization.dll'
    'zh-CN/Snoop.Next.Localization.resources.dll'
)
$packageArchitectures = [ordered] @{
    x86 = 0x014C
    x64 = 0x8664
    arm64 = 0xAA64
}
$mcpHostPaths = @(
    foreach ($architecture in $packageArchitectures.Keys) {
        "McpHost/$architecture/Snoop.McpHost.exe"
    }
    'McpHost/McpSdk-License.txt'
    'McpHost/McpSdk-ThirdPartyNotices.txt'
)
$uiaWorkerPaths = @(
    foreach ($architecture in $packageArchitectures.Keys) {
        "UiaWorker/$architecture/Snoop.Uia.Worker.exe"
    }
)
$probePaths = @(
    foreach ($runtime in @('net462', 'net6.0-windows')) {
        "$runtime/Snoop.Bridge.Contracts.dll"
        "$runtime/Snoop.Bridge.Probe.dll"
        "$runtime/Snoop.Bridge.Transport.dll"
    }
    'net462/Microsoft.Bcl.AsyncInterfaces.dll'
    'net462/System.Buffers.dll'
    'net462/System.IO.Pipelines.dll'
    'net462/System.Memory.dll'
    'net462/System.Numerics.Vectors.dll'
    'net462/System.Runtime.CompilerServices.Unsafe.dll'
    'net462/System.Text.Encodings.Web.dll'
    'net462/System.Text.Json.dll'
    'net462/System.Threading.Tasks.Extensions.dll'
    'net462/System.ValueTuple.dll'
)
$requiredPaths = @(
    'Snoop.exe'
    'Snoop.exe.config'
    'Snoop.com'
    'Snoop.com.config'
    'Snoop.Core.dll'
    'CommandLine.dll'
    'Scripts/Snoop.psm1'
    'net462/Snoop.Core.dll'
    'net462/System.Management.Automation.dll'
    'net6.0-windows/Snoop.Core.dll'
    'net6.0-windows/Snoop.Core.deps.json'
    'Snoop.GenericInjector.x86.dll'
    'Snoop.GenericInjector.x64.dll'
    'Snoop.GenericInjector.ARM64.dll'
    'Snoop.InjectorLauncher.x86.exe'
    'Snoop.InjectorLauncher.x86.exe.config'
    'Snoop.InjectorLauncher.x64.exe'
    'Snoop.InjectorLauncher.x64.exe.config'
    'Snoop.InjectorLauncher.ARM64.exe'
    'Snoop.InjectorLauncher.ARM64.dll'
    'Snoop.InjectorLauncher.ARM64.dll.config'
    'Snoop.InjectorLauncher.ARM64.deps.json'
    'Snoop.InjectorLauncher.ARM64.runtimeconfig.json'
) + $hostLocalization + $mcpHostPaths + $uiaWorkerPaths + $probePaths

Write-Host "MSI File table paths under INSTALLDIR in $($msi.Name):"
$actualPaths | Sort-Object | ForEach-Object { Write-Host "  $_" }

$problems = @(
    $requiredPaths | Where-Object { $_ -notin $actualPaths } | ForEach-Object { "Missing: $_" }
    $actualPaths |
        Where-Object { $_ -match '(^|/)Snoop\.Next\.Localization(\.resources)?\.dll$' -and $_ -notin $hostLocalization } |
        ForEach-Object { "Unexpected localization placement: $_" }
    $actualPaths |
        Where-Object { $_ -match '(^|/)Snoop\.McpHost\.exe$' -and $_ -notin $mcpHostPaths } |
        ForEach-Object { "Unexpected MCP Host placement: $_" }
    $actualPaths |
        Where-Object { $_ -match '(^|/)Snoop\.Uia\.Worker\.exe$' -and $_ -notin $uiaWorkerPaths } |
        ForEach-Object { "Unexpected UIA Worker placement: $_" }
)
if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "  $_" }
    throw "MSI payload verification failed with $($problems.Count) mismatches."
}
Write-Host "Verified $($requiredPaths.Count) required MSI install paths across $($actualPaths.Count) File table entries under INSTALLDIR."

if ($PortableZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archiveFile = Get-Item -LiteralPath $PortableZipPath
    $archive = [System.IO.Compression.ZipFile]::OpenRead($archiveFile.FullName)
    try {
        $requiredPortablePaths = $mcpHostPaths + $uiaWorkerPaths + $probePaths
        $portableEntries = @{}
        foreach ($entry in $archive.Entries) {
            $entryPath = $entry.FullName.Replace('\', '/')
            if ($entryPath -match '(^|/)Snoop\.McpHost\.exe$' -and $entryPath -notin $mcpHostPaths) {
                throw "Unexpected MCP Host placement in $($archiveFile.Name): $entryPath"
            }
            if ($entryPath -match '(^|/)Snoop\.Uia\.Worker\.exe$' -and $entryPath -notin $uiaWorkerPaths) {
                throw "Unexpected UIA Worker placement in $($archiveFile.Name): $entryPath"
            }
            if ($entryPath -in $requiredPortablePaths) {
                $portableEntries.Add($entryPath, $entry)
            }
        }
        foreach ($expectedPath in $requiredPortablePaths) {
            if (!$portableEntries.ContainsKey($expectedPath)) {
                throw "Missing from $($archiveFile.Name): $expectedPath"
            }
        }

        $portableExecutables = $uiaWorkerPaths + ($mcpHostPaths | Where-Object { $_ -like '*.exe' })
        foreach ($entryPath in $portableExecutables) {
            $architecture = ($entryPath -split '/')[1]
            $reader = [System.IO.BinaryReader]::new($portableEntries[$entryPath].Open())
            try {
                # Read the PE header sequentially because ZIP entry streams need not support seeking.
                $dosHeader = $reader.ReadBytes(64)
                if ($dosHeader.Length -ne 64 -or [BitConverter]::ToUInt16($dosHeader, 0) -ne 0x5A4D) {
                    throw "Invalid DOS header in $entryPath."
                }
                $peOffset = [BitConverter]::ToInt32($dosHeader, 60)
                if ($peOffset -lt 64 -or $peOffset -gt 65536) {
                    throw "Invalid PE header offset in $entryPath."
                }
                $null = $reader.ReadBytes($peOffset - 64)
                if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $packageArchitectures[$architecture]) {
                    throw "Expected a $architecture PE executable at $entryPath."
                }
            }
            finally {
                $reader.Dispose()
            }
        }
    }
    finally {
        $archive.Dispose()
    }
    Write-Host "Verified $($requiredPortablePaths.Count) required portable MCP Host, UIA Worker and Probe paths and all three PE architectures in $($archiveFile.Name)."
}
