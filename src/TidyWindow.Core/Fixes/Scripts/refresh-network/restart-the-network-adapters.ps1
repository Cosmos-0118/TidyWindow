# Restarts connected or disconnected physical Wi-Fi and Ethernet adapters without touching virtual or VPN adapters or fixed IP settings.
#use net
$list = @(adapters | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' -or $_.Status -eq 'Disconnected' })
$off = @(adapters 'Disabled')
foreach ($adapter in $off) { say ($adapter.Name + ' is switched off, so it was not restarted. Tick the option to switch on network adapters if you want it enabled.') }
if ($list.Count -eq 0) {
  say 'No switched-on Wi-Fi or Ethernet adapter was found, so there is nothing to restart.'
  if ($off.Count -gt 0) { exit 1 }
  exit 0
}
$wasUp = @($list | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' } | Microsoft.PowerShell.Core\ForEach-Object { $_.Name })
$failed = 0
foreach ($adapter in $list) {
  say ('Restarting ' + $adapter.Name)
  try { NetAdapter\Restart-NetAdapter -Name $adapter.Name -Confirm:$false }
  catch { $failed++; say ('Could not restart ' + $adapter.Name + ': ' + (reason $_)) }
}
$limit = [DateTime]::UtcNow.AddSeconds(30)
do {
  $waiting = @()
  foreach ($name in $wasUp) {
    $cur = NetAdapter\Get-NetAdapter -Name $name -ErrorAction SilentlyContinue
    if (-not $cur -or $cur.Status -ne 'Up') { $waiting += $name }
  }
  if ($waiting.Count -gt 0) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
} while ($waiting.Count -gt 0 -and [DateTime]::UtcNow -lt $limit)
if ($waiting.Count -gt 0) { say (($waiting -join ', ') + ' did not reconnect within 30 seconds.'); exit 1 }
if ($wasUp.Count -gt 0) { say (($wasUp -join ', ') + ' restarted and reconnected.') }
if ($failed -gt 0 -or $off.Count -gt 0) { exit 1 }
exit 0
