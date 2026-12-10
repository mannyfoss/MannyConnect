<#
.SYNOPSIS
  Removes earlier MannyConnect installs so a new MSI installs cleanly.

.DESCRIPTION
  Finds every MannyConnect installed by an MSI (all versions share one UpgradeCode, and any entry named
  "MannyConnect" in Programs and Features is included too), uninstalls them, then removes what an
  interrupted or failed upgrade can leave behind: the Program Files folder, the Start menu shortcut and
  HKLM\Software\MannyConnect.

  Your connection files and settings are NOT touched: they live in your own folders and %APPDATA%.

  Run it from an elevated PowerShell (it asks for elevation if needed):
    powershell -ExecutionPolicy Bypass -File .\Uninstall-OldMannyConnect.ps1
  Then install the new MSI.

.PARAMETER KeepVersion
  Keep installs of this version or newer, e.g. -KeepVersion 0.6.1. By default every version is removed.

.PARAMETER Yes
  Don't ask for confirmation (for scripted use). Combine with -WhatIf to only list what would be removed.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [version]$KeepVersion,
    [switch]$Yes
)

$ErrorActionPreference = 'Stop'
$UpgradeCode = '{6B3D2F0A-8E64-4C1B-9B2C-4D7E2A1F0C55}'

# --- Elevation --------------------------------------------------------------------------------------------
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Administrator rights are needed; asking Windows for them...'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($KeepVersion) { $argList += @('-KeepVersion', $KeepVersion.ToString()) }
    if ($Yes) { $argList += '-Yes' }
    if ($WhatIfPreference) { $argList += '-WhatIf' }
    $p = Start-Process -FilePath 'powershell.exe' -ArgumentList $argList -Verb RunAs -Wait -PassThru
    exit $p.ExitCode
}

function Get-VersionOrNull([string]$text) {
    $v = $null
    if ($text -and [version]::TryParse(($text -replace '[^0-9.].*$', ''), [ref]$v)) { return $v }
    return $null
}

# --- Find installs ----------------------------------------------------------------------------------------
$found = @{}   # ProductCode -> object

# 1. Windows Installer's own record of products with our UpgradeCode (the reliable way).
try {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    foreach ($code in $installer.RelatedProducts($UpgradeCode)) {
        $found[$code.ToUpperInvariant()] = [pscustomobject]@{
            ProductCode = $code.ToUpperInvariant()
            Name        = $installer.ProductInfo($code, 'ProductName')
            Version     = $installer.ProductInfo($code, 'VersionString')
            Location    = $installer.ProductInfo($code, 'InstallLocation')
        }
    }
} catch {
    Write-Warning "Couldn't query Windows Installer directly ($($_.Exception.Message)); using the registry only."
}

# 2. Programs and Features entries named MannyConnect (64-bit, 32-bit and per-user).
$uninstallKeys = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
foreach ($entry in Get-ItemProperty -Path $uninstallKeys -ErrorAction SilentlyContinue) {
    if ($entry.DisplayName -notlike 'MannyConnect*') { continue }
    $code = $entry.PSChildName.ToUpperInvariant()
    if ($code -notmatch '^\{[0-9A-F-]{36}\}$') {
        Write-Warning "Found '$($entry.DisplayName)' that wasn't installed by an MSI; remove it from Settings > Apps."
        continue
    }
    if (-not $found.ContainsKey($code)) {
        $found[$code] = [pscustomobject]@{
            ProductCode = $code; Name = $entry.DisplayName
            Version = $entry.DisplayVersion; Location = $entry.InstallLocation
        }
    }
}

$toRemove = @($found.Values | Where-Object {
    -not $KeepVersion -or -not (Get-VersionOrNull $_.Version) -or (Get-VersionOrNull $_.Version) -lt $KeepVersion
} | Sort-Object { Get-VersionOrNull $_.Version })

$programFolder = Join-Path $env:ProgramFiles 'MannyConnect'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\MannyConnect.lnk'
$regKey = 'HKLM:\SOFTWARE\MannyConnect'

if ($toRemove.Count -eq 0) {
    Write-Host 'No MannyConnect MSI installs to remove.'
} else {
    Write-Host 'MannyConnect installs found:'
    $toRemove | ForEach-Object { Write-Host ("  {0} {1}  {2}" -f $_.Name, $_.Version, $_.ProductCode) }
}

if (-not $Yes -and -not $WhatIfPreference) {
    $answer = Read-Host 'Uninstall these and clean up leftovers? Your connection files and settings are kept. [y/N]'
    if ($answer -notmatch '^(y|yes)$') { Write-Host 'Nothing changed.'; exit 0 }
}

# --- Close running copies ---------------------------------------------------------------------------------
$running = @(Get-Process -Name 'MannyConnect' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0 -and $PSCmdlet.ShouldProcess('MannyConnect.exe', 'Close running copies')) {
    Write-Host 'MannyConnect is running. Save your work; it will be closed in 10 seconds (Ctrl+C to stop).'
    Start-Sleep -Seconds 10
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep -Seconds 3
    Get-Process -Name 'MannyConnect' -ErrorAction SilentlyContinue | Stop-Process -Force
}

# --- Uninstall --------------------------------------------------------------------------------------------
$failed = 0
$rebootNeeded = $false
foreach ($p in $toRemove) {
    if (-not $PSCmdlet.ShouldProcess("$($p.Name) $($p.Version) $($p.ProductCode)", 'Uninstall')) { continue }
    $log = Join-Path $env:TEMP ("MannyConnect-uninstall-{0}.log" -f ($p.Version -replace '[^0-9.]', ''))
    Write-Host "Uninstalling $($p.Name) $($p.Version)..."
    $proc = Start-Process -FilePath 'msiexec.exe' -Wait -PassThru `
        -ArgumentList @('/x', $p.ProductCode, '/qn', '/norestart', '/l*v', "`"$log`"")
    switch ($proc.ExitCode) {
        0    { Write-Host '  Removed.' }
        1605 { Write-Host '  Was already gone.' }   # unknown product: registry entry was stale
        3010 { Write-Host '  Removed; Windows needs a restart to finish.'; $rebootNeeded = $true }
        1641 { Write-Host '  Removed; Windows is restarting.'; $rebootNeeded = $true }
        default {
            Write-Warning "  msiexec returned $($proc.ExitCode). Log: $log"
            $failed++
        }
    }
}

# --- Leftovers --------------------------------------------------------------------------------------------
# Only once no MannyConnect we were asked to remove is still registered, and never when one is being kept.
$kept = @($found.Values | Where-Object { $toRemove -notcontains $_ })
if ($failed -eq 0 -and $kept.Count -eq 0) {
    if ((Test-Path $programFolder) -and $PSCmdlet.ShouldProcess($programFolder, 'Delete leftover folder')) {
        Remove-Item -LiteralPath $programFolder -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path $programFolder) { Write-Warning "Couldn't fully delete $programFolder (a file may be in use)." }
        else { Write-Host "Deleted $programFolder" }
    }
    if ((Test-Path $shortcut) -and $PSCmdlet.ShouldProcess($shortcut, 'Delete leftover shortcut')) {
        Remove-Item -LiteralPath $shortcut -Force
        Write-Host "Deleted $shortcut"
    }
    if ((Test-Path $regKey) -and $PSCmdlet.ShouldProcess($regKey, 'Delete leftover registry key')) {
        Remove-Item -LiteralPath $regKey -Recurse -Force
        Write-Host "Deleted $regKey"
    }
} elseif ($failed -gt 0) {
    Write-Warning 'Leftover files were not touched because an uninstall failed.'
}

if ($failed -gt 0) { exit 1 }
if ($rebootNeeded) { Write-Host 'Restart Windows, then install the new MannyConnect MSI.'; exit 3010 }
Write-Host 'Done. You can now install the new MannyConnect MSI.'
exit 0
