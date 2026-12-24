#use devices
# Switches a device off and on again; true when it works afterwards. It is switched back on whatever happens in between. The step must be uninterruptible.
function restartDevice($device) {
  $name = deviceName $device
  say "Turning $name off and on"
  try {
    try { PnpDevice\Disable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
    finally { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop }
  } catch { say ("Could not restart ${name}: " + (reason $_)); return $false }
  deviceWorks $device
}
function enableDevice($device) {
  $name = deviceName $device
  try { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop } catch { say ("Could not switch on ${name}: " + (reason $_)); return $false }
  deviceWorks $device
}
function deviceWorks($device) {
  $limit = [DateTime]::UtcNow.AddSeconds(12)
  do { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1; $now = PnpDevice\Get-PnpDevice -InstanceId $device.InstanceId -ErrorAction SilentlyContinue } while ((-not $now -or $now.Status -ne 'OK') -and [DateTime]::UtcNow -lt $limit)
  [bool]($now -and $now.Status -eq 'OK')
}
