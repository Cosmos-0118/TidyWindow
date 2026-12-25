# Switches on disabled WAN Miniport adapters and restarts WAN Miniport adapters that report a Device Manager error.
# Healthy WAN Miniports and physical or third-party adapters are never touched.
#use devices
$codes = 10, 31, 37, 39, 41, 43
$found = @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { ($_.InstanceId -like 'SWD\MSRRAS\*' -or $_.FriendlyName -like '*WAN Miniport*') -and [int]$_.ConfigManagerErrorCode -ne 0 })
if ($found.Count -eq 0) { say 'All WAN Miniport adapters are already healthy, so none were touched.'; exit 0 }
$failed = 0
foreach ($dev in $found) {
  $name = deviceName $dev
  $code = [int]$dev.ConfigManagerErrorCode
  try {
    if ($code -eq 22) {
      PnpDevice\Enable-PnpDevice -InstanceId $dev.InstanceId -Confirm:$false -ErrorAction Stop
      fixed ($name + ' was turned off in Device Manager and is now turned on.')
      continue
    }
    if ($codes -notcontains $code) {
      say ($name + ' reports: ' + $dev.ProblemDescription + '. ' + (deviceHint $code))
      $failed++
      continue
    }
    say ('Restarting ' + $name)
    try { PnpDevice\Disable-PnpDevice -InstanceId $dev.InstanceId -Confirm:$false -ErrorAction Stop; Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
    finally { PnpDevice\Enable-PnpDevice -InstanceId $dev.InstanceId -Confirm:$false -ErrorAction Stop }
    $limit = [DateTime]::UtcNow.AddSeconds(10)
    do { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1; $now = PnpDevice\Get-PnpDevice -InstanceId $dev.InstanceId } while ($now.Status -ne 'OK' -and [DateTime]::UtcNow -lt $limit)
    if ($now.Status -eq 'OK') { fixed ($name + ' works again.') }
    else { say ($name + ' still reports a problem: ' + $now.ProblemDescription); $failed++ }
  } catch { $failed++; say ('Could not repair ' + $name + ': ' + (reason $_)) }
}
if ($failed -gt 0) { exit 1 }
exit 0
