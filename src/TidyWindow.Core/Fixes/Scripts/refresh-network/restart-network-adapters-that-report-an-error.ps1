# Restarts hardware PCI, USB, SD or ACPI network adapters that report a Device Manager error, and enables ones switched off in Device Manager.
# Virtual and VPN adapters are never touched.
#use devices
$codes = 10, 31, 37, 39, 41, 43
$found = @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -match '^(PCI|USB|SD|ACPI)\\' -and [int]$_.ConfigManagerErrorCode -ne 0 })
if ($found.Count -eq 0) { say 'No hardware network adapter reports an error.'; exit 0 }
$failed = 0
foreach ($device in $found) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  try {
    if ($code -eq 22) {
      PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop
      fixed ($name + ' was turned off in Device Manager and is now turned on.')
      continue
    }
    if ($codes -notcontains $code) {
      say ($name + ' reports: ' + $device.ProblemDescription + '. ' + (deviceHint $code))
      $failed++
      continue
    }
    say ('Restarting ' + $name)
    try { PnpDevice\Disable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop; Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
    finally { PnpDevice\Enable-PnpDevice -InstanceId $device.InstanceId -Confirm:$false -ErrorAction Stop }
    $limit = [DateTime]::UtcNow.AddSeconds(10)
    do { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1; $now = PnpDevice\Get-PnpDevice -InstanceId $device.InstanceId } while ($now.Status -ne 'OK' -and [DateTime]::UtcNow -lt $limit)
    if ($now.Status -eq 'OK') { fixed ($name + ' works again.') }
    else { say ($name + ' still reports a problem: ' + $now.ProblemDescription); $failed++ }
  } catch { $failed++; say ('Could not restart ' + $name + ': ' + (reason $_)) }
}
if ($failed -gt 0) { exit 1 }
exit 0
