# Switches on USB, Bluetooth, sound, camera, input and similar devices that are switched off in Device Manager.
#use devices
$off = @(disabledDevices 'USB', 'USBDevice', 'Bluetooth', 'Camera', 'Image', 'MEDIA', 'AudioEndpoint', 'HIDClass', 'Keyboard', 'Mouse', 'Ports', 'WPD', 'Biometric', 'SmartCardReader' | Microsoft.PowerShell.Core\Where-Object { -not (virtualDevice $_) })
if ($off.Count -eq 0) { say 'No device of these kinds is switched off.'; finish }
foreach ($device in $off) {
  $name = deviceName $device
  try { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; fixed "$name was switched on." }
  catch { problem "Could not switch on ${name}: $(reason $_)" }
}
finish
