# Switches the Bluetooth radio off and on again. Paired devices stay paired, and a radio that is switched off is left off.
#use restart-device
$found = @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.Class -eq 'Bluetooth' -and $_.InstanceId -notlike 'BTH*' -and -not (virtualDevice $_) })
if ($found.Count -eq 0) { say 'No Bluetooth adapter was found.'; finish }
foreach ($device in $found) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 22) { say "$name is switched off (code 22) and was left that way."; continue }
  if (restartDevice $device) { if ($code -ne 0) { fixed "$name works again." } else { say "$name is back." } }
  else { problem "$name does not work after being switched off and on." }
}
finish
