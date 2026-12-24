# Waits 20 seconds for OneDrive to start itself after a reset, and starts it in the background if it did not.
#use say
$path = @("$env:LOCALAPPDATA\Microsoft\OneDrive\OneDrive.exe", "$env:ProgramFiles\Microsoft OneDrive\OneDrive.exe", "${env:ProgramFiles(x86)}\Microsoft OneDrive\OneDrive.exe") | Microsoft.PowerShell.Core\Where-Object { Microsoft.PowerShell.Management\Test-Path -LiteralPath $_ } | Microsoft.PowerShell.Utility\Select-Object -First 1
if (-not $path -and -not (Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue)) { say 'OneDrive was not found on this PC.'; exit 1 }
Microsoft.PowerShell.Utility\Start-Sleep -Seconds 20
if (Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue) { say 'OneDrive restarted by itself after the reset.'; exit 0 }
if (-not $path) { say 'OneDrive was not found on this PC.'; exit 1 }
say 'OneDrive did not start by itself. Starting it now.'
Microsoft.PowerShell.Management\Start-Process -FilePath $path -ArgumentList '/background'
say 'OneDrive was started again after the reset.'
exit 0
