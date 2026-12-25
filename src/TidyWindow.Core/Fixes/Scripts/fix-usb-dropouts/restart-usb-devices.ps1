# Switches USB hubs, controllers and devices that report an error off and on again.
#use restart-device
$classes = 'USB'
$codes = 10, 31, 39, 41, 43
$problems = @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $classes -contains $_.Class -and $codes -contains [int]$_.ConfigManagerErrorCode })
if ($problems.Count -eq 0) { say 'No USB device has an error that a restart helps with.'; finish }
foreach ($device in $problems) {
  $name = deviceName $device
  if (restartDevice $device) { fixed "$name works again." } else { problem "$name still reports an error after being switched off and on." }
}
finish
