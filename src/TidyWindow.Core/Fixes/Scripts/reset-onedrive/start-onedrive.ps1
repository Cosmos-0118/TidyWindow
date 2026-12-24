# Starts OneDrive in the background without resetting its sync database.
#use say
$path = @("$env:LOCALAPPDATA\Microsoft\OneDrive\OneDrive.exe", "$env:ProgramFiles\Microsoft OneDrive\OneDrive.exe", "${env:ProgramFiles(x86)}\Microsoft OneDrive\OneDrive.exe") | Microsoft.PowerShell.Core\Where-Object { Microsoft.PowerShell.Management\Test-Path -LiteralPath $_ } | Microsoft.PowerShell.Utility\Select-Object -First 1
if (Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue) { say 'OneDrive is running.'; exit 0 }
if (-not $path) { say 'OneDrive was not found on this PC.'; exit 1 }
Microsoft.PowerShell.Management\Start-Process -FilePath $path -ArgumentList '/background'
say 'OneDrive was started again.'
exit 0
