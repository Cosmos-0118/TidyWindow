# Removes DNS servers that were set by hand and do not answer, so Windows uses the ones the router gives. An adapter whose own servers
# work, such as a Pi-hole or a work server, is left alone. What was set is written out.
#use net
$failed = 0; $changed = 0
foreach ($adapter in @(adapters | Microsoft.PowerShell.Core\Where-Object { $_.Status -in 'Up', 'Disconnected' })) {
  $was = @(manualDns $adapter)
  if ($was.Count -eq 0) { say ($adapter.Name + ' gets its DNS servers from the router.'); continue }
  if ($adapter.Status -ne 'Up') { say ($adapter.Name + ' is not connected, so its DNS servers could not be tried. They were left alone: ' + ($was -join ', ')); continue }
  $dead = @($was | Microsoft.PowerShell.Core\Where-Object { -not ((nameResolves 'www.msftconnecttest.com' $_) -or (nameResolves 'www.cloudflare.com' $_)) })
  if ($dead.Count -eq 0) { say ($adapter.Name + ' uses DNS servers set by hand, and they answer. They were left alone: ' + ($was -join ', ')); continue }
  try { DnsClient\Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses; $changed++; fixed ($adapter.Name + ' gets its DNS servers from the router again. They were set by hand to ' + ($was -join ', ') + '.') }
  catch { $failed++; say ('Could not change ' + $adapter.Name + ': ' + (reason $_)) }
}
if ($changed -eq 0 -and $failed -eq 0) { say 'Nothing was changed.' }
if ($failed -gt 0) { exit 1 }
exit 0
