# Turns System Protection on for the system drive, which Windows needs for restore points. Nothing changes if it is already on.
#use say
$drive = $env:SystemDrive + '\'
$before = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore' -ErrorAction SilentlyContinue).RPSessionInterval
Microsoft.PowerShell.Management\Enable-ComputerRestore -Drive $drive
if ($before -eq 0) { fixed ('System Protection was off and is on now for ' + $drive) } else { say ('System Protection is on for ' + $drive) }
