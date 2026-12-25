#use net
# Makes connected Wi-Fi and Ethernet adapters use Cloudflare and Google for DNS, after making sure those answer from here. True when it worked.
function usePublicDns {
  $up = @(adapters 'Up')
  if ($up.Count -eq 0) { say 'No Wi-Fi or Ethernet adapter is connected, so there is nothing to change.'; return $false }
  if (-not ((nameResolves 'www.msftconnecttest.com' '1.1.1.1') -or (nameResolves 'www.msftconnecttest.com' '8.8.8.8'))) {
    say 'Neither 1.1.1.1 nor 8.8.8.8 answers DNS questions from here, so switching to them would not help. Nothing was changed.'
    next 'Something between this PC and the internet blocks DNS. Disconnect any VPN, then restart the router.'
    return $false
  }
  $worked = $true
  foreach ($adapter in $up) {
    $was = @((DnsClient\Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ErrorAction SilentlyContinue).ServerAddresses | Microsoft.PowerShell.Core\Where-Object { $_ -and $_ -notlike 'fec0:*' })
    $servers = @('1.1.1.1', '8.8.8.8')
    # Windows also asks the IPv6 servers, so leaving dead ones in place could undo the change.
    if (@($was | Microsoft.PowerShell.Core\Where-Object { "$_".Contains(':') }).Count -gt 0) { $servers += '2606:4700:4700::1111', '2001:4860:4860::8888' }
    try { DnsClient\Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ServerAddresses $servers; fixed ($adapter.Name + ' uses Cloudflare and Google for DNS now. Before, it used ' + ($was -join ', ') + '.') }
    catch { $worked = $false; say ('Could not change ' + $adapter.Name + ': ' + (reason $_)) }
  }
  return $worked
}
