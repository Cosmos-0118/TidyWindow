# Switches the devices that report an error off and on again. Only USB, Bluetooth, sound, camera, input and similar devices are ever touched.
#use restart-device
$classes = 'USB', 'USBDevice', 'Bluetooth', 'Camera', 'Image', 'MEDIA', 'AudioEndpoint', 'AudioProcessingObject', 'HIDClass', 'Keyboard', 'Mouse', 'Ports', 'WPD', 'Biometric', 'SmartCardReader'
$codes = 10, 31, 37, 39, 41, 43, 47
$problems = @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -ne 0 })
if ($problems.Count -eq 0) { say 'No device reports a problem, so there is nothing to restart.'; finish }
foreach ($device in $problems) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 22) { say "${name}: switched off (code 22) and left that way."; continue }
  if (virtualDevice $device) { say "${name}: a software device, which is not restarted here."; continue }
  if ($classes -notcontains $device.Class) { say "${name}: devices of this kind are not restarted here. Next step: $(deviceHint $code)"; continue }
  if ($codes -notcontains $code) { say "${name}: restarting does not help with code $code. Next step: $(deviceHint $code)"; continue }
  if (restartDevice $device) { fixed "$name works again." }
  else { problem "$name still reports an error after being switched off and on." }
}
finish
