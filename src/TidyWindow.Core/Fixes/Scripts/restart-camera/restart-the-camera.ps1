# Switches the camera off and on again. A camera that is switched off is left off.
#use restart-device, camera
$found = @(cameras | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -ne 22 })
if ($found.Count -eq 0) { say 'No camera that is switched on was found.'; finish }
foreach ($device in $found) {
  $name = deviceName $device
  $was = [int]$device.ConfigManagerErrorCode
  if (restartDevice $device) { if ($was -ne 0) { fixed "$name works again." } else { say "$name is back." } }
  else { problem "$name does not work after being switched off and on." }
}
finish
