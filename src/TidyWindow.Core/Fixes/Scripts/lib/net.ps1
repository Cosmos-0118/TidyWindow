#use say
# Wi-Fi and Ethernet adapters; Hyper-V, VPN and other virtual ones are left out. Wrap the call in @( ).
function adapters([string]$status = '') { NetAdapter\Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { -not $status -or $_.Status -eq $status } }
# Whether something answers on a TCP port. Works where pings are blocked.
function tcpAnswers([string]$address, [int]$port, [int]$wait = 3000) {
  $client = [System.Net.Sockets.TcpClient]::new()
  try { $client.ConnectAsync($address, $port).Wait($wait) -and $client.Connected } catch { $false } finally { $client.Dispose() }
}
# The internet by address, without needing DNS.
function internetAnswers { (tcpAnswers '1.1.1.1' 443) -or (tcpAnswers '8.8.8.8' 443) -or (tcpAnswers '9.9.9.9' 443) }
# Whether a name can be looked up, with the DNS servers in use or with one that is named. The hosts file does not count.
function nameResolves([string]$name = 'www.msftconnecttest.com', [string]$server = '') {
  $ask = @{ Name = $name; Type = 'A'; DnsOnly = $true; NoHostsFile = $true; QuickTimeout = $true; ErrorAction = 'Stop' }
  if ($server) { $ask.Server = $server }
  try { @(DnsClient\Resolve-DnsName @ask).Count -gt 0 } catch { $false }
}
function airplaneMode { $r = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\RadioManagement' -Name SystemRadioState -ErrorAction SilentlyContinue; [bool]($r -and $r.SystemRadioState -eq 1) }
# The DNS servers a person or program set by hand on an adapter; none when they come from the router. Wrap the call in @( ).
function manualDns($adapter) {
  foreach ($stack in 'Tcpip', 'Tcpip6') {
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $stack + '\Parameters\Interfaces\' + $adapter.InterfaceGuid
    $value = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $key -Name NameServer -ErrorAction SilentlyContinue).NameServer
    if ($value) { $value -split '[, ]+' }
  }
}
