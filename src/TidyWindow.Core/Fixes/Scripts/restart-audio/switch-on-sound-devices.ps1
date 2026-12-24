# Switches on sound devices that are switched off in Device Manager.
#use devices
$off = @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -eq 22 -and 'MEDIA', 'AudioEndpoint' -contains $_.Class })
if ($off.Count -eq 0) { say 'No sound device is switched off in Device Manager.'; finish }
foreach ($device in $off) {
  $name = deviceName $device
  try { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; fixed "$name was switched on." }
  catch { problem "Could not switch on ${name}: $(reason $_)" }
}
finish
