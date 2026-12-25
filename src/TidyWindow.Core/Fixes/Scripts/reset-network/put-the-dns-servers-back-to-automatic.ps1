# Removes DNS servers set by hand on Wi-Fi and Ethernet adapters so Windows uses the ones the router gives. The old values are written out.
#use net
$list = @(adapters | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' -or $_.Status -eq 'Disconnected' })
if ($list.Count -eq 0) { say 'No switched-on Wi-Fi or Ethernet adapter was found, so there is nothing to reset.'; exit 0 }
$failed = 0
foreach ($adapter in $list) {
  $was = @(manualDns $adapter)
  if ($was.Count -eq 0) { say ($adapter.Name + ' already gets its DNS servers automatically.'); continue }
  try {
    DnsClient\Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses
    fixed ($adapter.Name + ': removed DNS servers set by hand (' + ($was -join ', ') + '). Windows now uses the ones your router gives.')
  } catch { $failed++; say ('Could not reset the DNS servers of ' + $adapter.Name + ': ' + (reason $_)) }
}
if ($failed -gt 0) { exit 1 }
exit 0
