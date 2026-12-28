# Breaks real, harmless per-user apps on this PC so Repair can be checked against a real Windows Installer.
#   -Phase Install   backs up the Installer registry, installs Python (Burn + MSI) and WinSCP 6.7 (Inno Setup)
#   -Phase Break     deletes that Python's Package Cache folders and WinSCP's unins* files (what a cleaner or a crash does)
#   -Phase BreakFiles moves that Python's program folder away, as deleting it by hand does: Repair has to find every package of it and put the files back
#   -Phase Check     shows what Windows itself sees; run it before and after Repair
#   -Phase Cleanup   removes whatever is left of both apps
# WinSCP and Streamlink are left alone when they are already on this PC: they are then somebody's own, and Cleanup uninstalls what this script installed (it is noted in the backup folder).
# Use a Python release whose setup is still validly signed (Repair refuses to run an unsigned or revoked one, and checks revocation online): 3.12.8's signing certificate has been revoked.
param([ValidateSet('Install', 'Break', 'BreakFiles', 'Check', 'Cleanup')] [string] $Phase = 'Check',
      [string] $PythonVersion = '3.12.10',
      [string] $Backup = "$env:TEMP\tidywindow-live-backup")

$winscp = Join-Path $env:LOCALAPPDATA 'Programs\WinSCP'
$streamlink = Join-Path $env:LOCALAPPDATA 'Programs\Streamlink'   # NSIS; its list entry is in HKLM, so repairing it needs the administrator helper
$cache = Join-Path $env:LOCALAPPDATA 'Package Cache'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$series = ($PythonVersion -split '\.')[0..1] -join '.'
$python = Join-Path $env:LOCALAPPDATA "Programs\Python\Python$($series -replace '\.','')"
$installed = Join-Path $Backup 'installed-by-this-script.txt'

function Test-Listed([string] $name) {
    foreach ($root in 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
        if (Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath } | Where-Object { $_.DisplayName -like "$name*" }) { return $true }
    }
    return $false
}
function Test-Ours([string] $id) { (Test-Path $installed) -and ((Get-Content $installed) -contains $id) }

switch ($Phase) {
    'Install' {
        New-Item -ItemType Directory -Force $Backup | Out-Null
        reg export "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\$sid" "$Backup\userdata-me.reg" /y
        reg export "HKLM\SOFTWARE\Classes\Installer" "$Backup\hklm-classes-installer.reg" /y
        reg export "HKCU\SOFTWARE\Microsoft\Installer" "$Backup\hkcu-installer.reg" /y
        reg export "HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall" "$Backup\hkcu-uninstall.reg" /y
        if (Test-Listed "Python $series") { "Python $series is already installed and is left alone." }
        else { Add-Content $installed "Python.Python.$series"; winget install --id "Python.Python.$series" --exact --version $PythonVersion --scope user --silent --custom 'Include_launcher=0 Include_test=0 Include_doc=0 Shortcuts=0 PrependPath=0' }
        if (Test-Listed 'WinSCP') { 'WinSCP is already installed and is left alone.' }
        else { Add-Content $installed 'WinSCP.WinSCP'; winget install --id WinSCP.WinSCP --exact --version 6.7 --scope user --silent }
        if (Test-Listed 'Streamlink') { 'Streamlink is already installed and is left alone.' }
        else { Add-Content $installed 'Streamlink.Streamlink'; winget install --id Streamlink.Streamlink --exact --scope user --silent }
        "Backups in $Backup"
    }
    'BreakFiles' {
        if (-not (Test-Ours "Python.Python.$series")) { throw "Python $series was not installed by this script." }
        Move-Item $python (Join-Path $Backup "python-$(Get-Date -Format HHmmss)")
        "Moved $python to $Backup"
    }
    'Break' {
        if (-not (Test-Ours "Python.Python.$series")) { throw "Python $series was not installed by this script." }
        # only this test install's folders: the bundle and its MSIs ({guid}v<version>...), never other programs' caches
        Get-ChildItem $cache -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like "{*}v$PythonVersion*" -or (Get-ChildItem $_.FullName -Filter "python-$PythonVersion-*.exe" -ErrorAction SilentlyContinue) } |
            ForEach-Object { $_.FullName; Remove-Item $_.FullName -Recurse -Force }
        if (Test-Ours 'WinSCP.WinSCP') { Get-ChildItem $winscp -Filter 'unins*' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName; Remove-Item $_.FullName -Force } }
        if (Test-Ours 'Streamlink.Streamlink') { Get-ChildItem $streamlink -Filter 'uninstall.exe' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName; Remove-Item $_.FullName -Force } }
    }
    'Check' {
        $i = New-Object -ComObject WindowsInstaller.Installer
        "-- Windows Installer products named Python ${series}:"
        $i.ProductsEx('', '', 7) | Where-Object { $_.InstallProperty('ProductName') -like "Python $series*" } | ForEach-Object { $_.InstallProperty('ProductName') }
        '-- Add/Remove Programs entries:'
        foreach ($root in 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall') {
            Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath } |
                Where-Object { $_.DisplayName -like "Python $series*" -or $_.DisplayName -like 'WinSCP*' -or $_.DisplayName -like 'Streamlink*' } |
                ForEach-Object { '{0} | {1}' -f $_.DisplayName, $_.UninstallString }
        }
        '-- WinSCP uninstaller present: ' + [bool](Get-ChildItem $winscp -Filter 'unins*.exe' -ErrorAction SilentlyContinue)
        '-- Streamlink uninstaller present: ' + (Test-Path "$streamlink\uninstall.exe")
        '-- Python files present: '+ (Test-Path "$env:LOCALAPPDATA\Programs\Python\Python$($series -replace '\.','')\python.exe")
    }
    'Cleanup' {
        foreach ($id in "Python.Python.$series", 'WinSCP.WinSCP', 'Streamlink.Streamlink') {
            if (Test-Ours $id) { winget uninstall --id $id --exact --silent } else { "$id was not installed by this script and is left alone." }
        }
        if (Test-Ours "Python.Python.$series") { Remove-Item $python -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Ours 'WinSCP.WinSCP') { Remove-Item $winscp -Recurse -Force -ErrorAction SilentlyContinue }
        Remove-Item $installed -ErrorAction SilentlyContinue
    }
}
