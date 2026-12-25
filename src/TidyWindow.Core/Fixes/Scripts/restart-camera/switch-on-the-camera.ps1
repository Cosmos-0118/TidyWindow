# Switches on a camera that is switched off in Device Manager.
#use camera
$off = @(cameras | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -eq 22 })
if ($off.Count -eq 0) { say 'No camera is switched off in Device Manager.'; finish }
foreach ($device in $off) {
  $name = deviceName $device
  try { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; fixed "$name was switched on." }
  catch { problem "Could not switch on ${name}: $(reason $_)" }
}
finish
