# Makes the hibernation file again by turning hibernation off and on, only where it is already on.
#use say
$power = "$env:SystemRoot\System32\powercfg.exe"
$on = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Power' -Name HibernateEnabled).HibernateEnabled
if ($on -ne 1) { say 'Hibernation is turned off on this PC, so it was left off.'; exit 0 }
& $power /hibernate off
$off = $LASTEXITCODE
& $power /hibernate on
if ($LASTEXITCODE -ne 0) { problem 'Hibernation could not be turned back on.'; next 'Run powercfg /hibernate on in an administrator terminal.'; exit 1 }
if ($off -ne 0) { say 'Windows did not turn hibernation off, so the file was not made again.'; exit 1 }
say 'The hibernation file was made again.'
