# Removes the DNS servers that were set by hand on Wi-Fi and Ethernet adapters, so Windows uses the ones the router gives. The old ones are written out.
#use net
$failed = 0; $changed = 0
foreach ($adapter in @(adapters | Microsoft.PowerShell.Core\Where-Object { $_.Status -in 'Up', 'Disconnected' })) {
  $was = @(manualDns $adapter)
  if ($was.Count -eq 0) { say ($adapter.Name + ' already gets its DNS servers from the router.'); continue }
  try { DnsClient\Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses; $changed++; fixed ($adapter.Name + ' gets its DNS servers from the router again. They were set by hand to ' + ($was -join ', ') + '.') }
  catch { $failed++; say ('Could not change ' + $adapter.Name + ': ' + (reason $_)) }
}
if ($changed -eq 0 -and $failed -eq 0) { say 'No DNS server was set by hand, so nothing was changed.' }
if ($failed -gt 0) { exit 1 }
exit 0
