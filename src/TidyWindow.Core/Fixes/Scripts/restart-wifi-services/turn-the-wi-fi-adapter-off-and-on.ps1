# Switches on a disabled Wi-Fi adapter or restarts a physical Wi-Fi adapter and waits up to 30 seconds for it to reconnect. Ethernet is not touched.
#use net-diag
$list = @(wifiAdapters)
if ($list.Count -eq 0) { say 'No Wi-Fi adapter was found, so there is nothing to restart.'; exit 0 }
$failed = 0; $names = @(); $wasOff = @()
foreach ($adapter in $list) {
  try {
    if ($adapter.Status -eq 'Disabled') {
      say ($adapter.Name + ' is switched off, so it is being switched on.')
      NetAdapter\Enable-NetAdapter -Name $adapter.Name -Confirm:$false
      $names += $adapter.Name; $wasOff += $adapter.Name
    } else {
      say ('Turning ' + $adapter.Name + ' off and on.')
      NetAdapter\Restart-NetAdapter -Name $adapter.Name -Confirm:$false
      $names += $adapter.Name
    }
  } catch { $failed++; say ('Could not restart ' + $adapter.Name + ': ' + (reason $_)) }
}
$limit = [DateTime]::UtcNow.AddSeconds(30)
do {
  $waiting = @()
  foreach ($name in $names) {
    $cur = NetAdapter\Get-NetAdapter -Name $name -ErrorAction SilentlyContinue
    if (-not $cur -or $cur.Status -ne 'Up') { $waiting += $name }
  }
  if ($waiting.Count -gt 0) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
} while ($waiting.Count -gt 0 -and [DateTime]::UtcNow -lt $limit)
if ($waiting.Count -gt 0) { say (($waiting -join ', ') + ' did not reconnect within 30 seconds. It reconnects once a known network is in range.'); exit 1 }
if ($wasOff.Count -gt 0) { fixed (($wasOff -join ', ') + ' was turned on and is connected.') }
$restarted = @($names | Microsoft.PowerShell.Core\Where-Object { $wasOff -notcontains $_ })
if ($restarted.Count -gt 0) { say (($restarted -join ', ') + ' restarted and is connected again.') }
if ($failed -gt 0) { exit 1 }
exit 0
