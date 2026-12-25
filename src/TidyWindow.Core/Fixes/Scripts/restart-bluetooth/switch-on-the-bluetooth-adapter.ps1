# Switches on a Bluetooth radio that is switched off in Device Manager.
#use devices
$off = @(disabledDevices 'Bluetooth' | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -notlike 'BTH*' })
if ($off.Count -eq 0) { say 'No Bluetooth adapter is switched off in Device Manager.'; finish }
foreach ($device in $off) {
  $name = deviceName $device
  try { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; fixed "$name was switched on." }
  catch { problem "Could not switch on ${name}: $(reason $_)" }
}
finish
