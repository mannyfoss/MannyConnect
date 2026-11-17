# MannyConnect test lab: runs once at first logon of an unattended Windows install (see autounattend.xml).
# Installs the Proxmox guest tools, turns on OpenSSH (key-only, for the lab host's key), keeps the VM awake,
# and marks the lab network as private. Logs to C:\lab-setup.log.
Start-Transcript -Path C:\lab-setup.log -Append
$ErrorActionPreference = 'Continue'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

# Guest tools (QEMU guest agent + remaining virtio drivers) from the virtio-win CD.
$tools = Get-PSDrive -PSProvider FileSystem | ForEach-Object { Join-Path $_.Root 'virtio-win-guest-tools.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($tools) { Start-Process $tools -ArgumentList '/install', '/quiet', '/norestart' -Wait; "guest tools: $tools" } else { 'guest tools: CD not found' }

# The lab network is private (it is isolated by the host).
Get-NetConnectionProfile | Set-NetConnectionProfile -NetworkCategory Private

# Stay awake: the VM is driven remotely.
powercfg /change standby-timeout-ac 0
powercfg /change monitor-timeout-ac 0

# OpenSSH server, key authentication only, for remote administration from the Proxmox host.
# Built in from Windows 10 1809 / Server 2019; older versions get Microsoft's Win32-OpenSSH release.
$builtIn = $null
try { $builtIn = Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0 -ErrorAction Stop } catch { "built-in OpenSSH unavailable: $_" }
if (-not (Get-Service sshd -ErrorAction SilentlyContinue)) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $zip = Join-Path $env:TEMP 'OpenSSH-Win64.zip'
    Invoke-WebRequest -UseBasicParsing 'https://github.com/PowerShell/Win32-OpenSSH/releases/latest/download/OpenSSH-Win64.zip' -OutFile $zip
    Expand-Archive $zip -DestinationPath $env:ProgramFiles -Force
    $dir = Join-Path $env:ProgramFiles 'OpenSSH-Win64'
    & (Join-Path $dir 'install-sshd.ps1')
    New-NetFirewallRule -Name sshd -DisplayName 'OpenSSH Server (sshd)' -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
    Start-Service sshd   # creates the default sshd_config
}
$keys = 'C:\ProgramData\ssh\administrators_authorized_keys'
New-Item -ItemType Directory -Force -Path C:\ProgramData\ssh | Out-Null
Copy-Item (Join-Path $here 'authorized_keys') $keys -Force
icacls $keys /inheritance:r /grant 'Administrators:F' /grant 'SYSTEM:F' | Out-Null
Set-Service sshd -StartupType Automatic
Start-Service sshd
$cfg = 'C:\ProgramData\ssh\sshd_config'
if (Test-Path $cfg) {
    (Get-Content $cfg) -replace '^#?PasswordAuthentication .*', 'PasswordAuthentication no' | Set-Content $cfg
    Restart-Service sshd
}
New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -PropertyType String -Force | Out-Null

'lab setup finished'
Stop-Transcript
