param(
    [string]$SimHubDirectory = "C:\Program Files (x86)\SimHub",
    [string]$DefinitionPath = (Join-Path $PSScriptRoot "StarWarsSquadrons.simdef"),
    [switch]$InstallToSimHub = $true,
    [switch]$SkipShakeItProfile = $false
)

$ErrorActionPreference = 'Stop'

# Note: Run with Windows PowerShell 5.1 (powershell.exe) because SimHub.Plugins.dll targets .NET Framework.
$assemblyPath = Join-Path $SimHubDirectory 'SimHub.Plugins.dll'
if (-not (Test-Path -LiteralPath $assemblyPath)) {
    throw "SimHub.Plugins.dll not found at '$assemblyPath'. Pass -SimHubDirectory with your SimHub installation path."
}
if (-not (Test-Path -LiteralPath $DefinitionPath)) {
    throw "Definition file not found at '$DefinitionPath'."
}

$newtonsoftPath = Join-Path $SimHubDirectory 'Newtonsoft.Json.dll'
if (Test-Path -LiteralPath $newtonsoftPath) {
    [void][Reflection.Assembly]::LoadFrom($newtonsoftPath)
}
$assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)

$inputDef = Get-Content -LiteralPath $DefinitionPath -Raw | ConvertFrom-Json
$manifest = New-Object SimHub.Plugins.ExternalSims.ExternalSimManifest
$manifest.Name = $inputDef.Name
$manifest.UniqueId = [guid]$inputDef.UniqueId
$manifest.DefaultUDPPort = [int]$inputDef.DefaultUDPPort
$manifest.TelemetryBehaviour.GameFamily = $inputDef.TelemetryBehaviour.GameFamily
$manifest.TelemetryBehaviour.DefaultMaxSpeed = [double]$inputDef.TelemetryBehaviour.DefaultMaxSpeed
$manifest.TelemetryBehaviour.HasRumbleStripsContactSurface = [bool]$inputDef.TelemetryBehaviour.HasRumbleStripsContactSurface
$manifest.ManagerVersion = if ($inputDef.ManagerVersion) { [int]$inputDef.ManagerVersion } else { 3 }
if ($inputDef.IconPath) { $manifest.IconPath = $inputDef.IconPath }
$manifest.TelemetryDefinition.LayoutMajorVersion = [int]$inputDef.TelemetryDefinition.LayoutMajorVersion
$manifest.TelemetryDefinition.LayoutMinorVersion = [int]$inputDef.TelemetryDefinition.LayoutMinorVersion

foreach ($field in $inputDef.TelemetryDefinition.Fields) {
    if ($field.TypeName -eq 'StandardField') {
        $typed = New-Object SimHub.Plugins.ExternalSims.Fields.StandardFields.StandardField
        $typed.FieldType = [Enum]::Parse(
            [SimHub.Plugins.ExternalSims.Fields.StandardFields.StandardFieldType],
            $field.FieldType
        )
    } else {
        $typed = New-Object SimHub.Plugins.ExternalSims.Fields.CustomFields.CustomTelemetryField
        $typed.Name = $field.Name
        if ($field.DisplayName) { $typed.DisplayName = $field.DisplayName }
        $typed.Comment = $field.Comment
        $typed.BinaryType = $field.BinaryType
        if ($field.Length) { $typed.Length = [int]$field.Length }
    }
    $manifest.TelemetryDefinition.Fields.Add($typed)
}

foreach ($proc in $inputDef.DetectionProcesses) {
    $det = New-Object SimHub.Plugins.ExternalSims.ExternalSimProcessDetection
    $det.ProcessName = $proc.ProcessName
    $manifest.DetectionProcesses.Add($det)
}

# Save recomputed signatures back to the local .simdef so the WPF app loads exact GameSignature & TelemetrySignature.
$manifest.SaveToFile($DefinitionPath)

if ($manifest.PacketLength -ne 568) {
    Write-Warning "SimHub computed PacketLength=$($manifest.PacketLength), expected 568. Check field order/types."
}

if ($InstallToSimHub) {
    $externalSimsRoot = Join-Path $env:LOCALAPPDATA "SimHub\ExternalSims"
    $defInstallDir = Join-Path $externalSimsRoot "Definitions\StarWarsSquadrons"
    $regInstallDir = Join-Path $externalSimsRoot "Registrations"

    New-Item -ItemType Directory -Force -Path $defInstallDir | Out-Null
    New-Item -ItemType Directory -Force -Path $regInstallDir | Out-Null

    $installedDefPath = Join-Path $defInstallDir "StarWarsSquadrons.simdef"
    Copy-Item -LiteralPath $DefinitionPath -Destination $installedDefPath -Force

    if ($manifest.IconPath) {
        $srcIconPath = Join-Path (Split-Path -Parent $DefinitionPath) $manifest.IconPath
        if (Test-Path -LiteralPath $srcIconPath) {
            Copy-Item -LiteralPath $srcIconPath -Destination (Join-Path $defInstallDir $manifest.IconPath) -Force
        }
    }

    $shlinkPath = Join-Path $regInstallDir ("{0}.shlink" -f $manifest.UniqueId.ToString())
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($shlinkPath, $installedDefPath, $utf8NoBom)

    Write-Output "InstalledSimDef=$installedDefPath"
    Write-Output "InstalledShLink=$shlinkPath"

    if (-not $SkipShakeItProfile) {
        $srcProfilePath = Join-Path (Split-Path -Parent $DefinitionPath) "MotionForge.siprofile"
        if (Test-Path -LiteralPath $srcProfilePath) {
            $discoveryProfilePath = Join-Path $defInstallDir "MotionForge.siprofile"
            Copy-Item -LiteralPath $srcProfilePath -Destination $discoveryProfilePath -Force
            Write-Output "InstalledShakeItDiscoveryCopy=$discoveryProfilePath"

            $profilesDir = Join-Path $SimHubDirectory "PluginsData\Common\ShakeItBassShakersProfiles"
            if (-not (Test-Path -LiteralPath $SimHubDirectory)) {
                $profilesDir = Join-Path $env:LOCALAPPDATA "SimHub\PluginsData\Common\ShakeItBassShakersProfiles"
            }

            try {
                New-Item -ItemType Directory -Force -Path $profilesDir | Out-Null
                $destProfilePath = Join-Path $profilesDir "MotionForge.siprofile"
                $srcHash = (Get-FileHash -LiteralPath $srcProfilePath -Algorithm SHA256).Hash
                if (Test-Path -LiteralPath $destProfilePath) {
                    $destHash = (Get-FileHash -LiteralPath $destProfilePath -Algorithm SHA256).Hash
                    if ($destHash -ne $srcHash) {
                        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
                        $backupPath = Join-Path $profilesDir ("MotionForge.backup.{0}.siprofile" -f $stamp)
                        Copy-Item -LiteralPath $destProfilePath -Destination $backupPath -Force
                        Write-Output "BackedUpShakeItProfile=$backupPath"
                        Copy-Item -LiteralPath $srcProfilePath -Destination $destProfilePath -Force
                    }
                } else {
                    Copy-Item -LiteralPath $srcProfilePath -Destination $destProfilePath -Force
                }
                Write-Output "InstalledShakeItProfile=$destProfilePath"
            } catch {
                Write-Warning "Could not install ShakeIt profile into '$profilesDir': $($_.Exception.Message)"
            }
        }
    }
}

Write-Output ("GameSignature={0}" -f $manifest.GameSignature)
Write-Output ("GameSignatureHex=0x{0:X8}" -f $manifest.GameSignature)
Write-Output ("TelemetrySignature={0}" -f $manifest.TelemetrySignature)
Write-Output ("TelemetrySignatureHex=0x{0:X8}" -f $manifest.TelemetrySignature)
Write-Output ("PacketLength={0}" -f $manifest.PacketLength)
Write-Output ("DefaultUDPPort={0}" -f $manifest.DefaultUDPPort)
