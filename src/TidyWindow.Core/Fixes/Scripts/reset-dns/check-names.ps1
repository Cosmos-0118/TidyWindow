# Looks up website names with the DNS servers each connected adapter uses, asks every server by itself, and looks for DNS rules
# and hosts file entries that a removed VPN or tool left behind. Nothing is changed.
#use net, services
$up = @(adapters 'Up')
if ($up.Count -eq 0) { say 'No Wi-Fi or Ethernet adapter is connected, so there is no DNS to check.'; next 'Connect to a network first. If you cannot, run Diagnose internet and network problems.'; exit 0 }
$dead = @(); $alive = 0; $byHand = @()
foreach ($adapter in $up) {
  $hand = @(manualDns $adapter)
  $servers = @((DnsClient\Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ErrorAction SilentlyContinue).ServerAddresses | Microsoft.PowerShell.Core\Where-Object { $_ -and $_ -notlike 'fec0:*' } | Microsoft.PowerShell.Utility\Select-Object -Unique)
  $source = 'from the router'; if ($hand.Count -gt 0) { $source = 'set by hand' }
  if ($servers.Count -eq 0) { say ($adapter.Name + ' has no DNS server.'); continue }
  say ($adapter.Name + ', DNS servers ' + $source + ':')
  foreach ($server in $servers) {
    $answers = (nameResolves 'www.msftconnecttest.com' $server) -or (nameResolves 'www.cloudflare.com' $server)
    if ($answers) { $alive++; say "  $server answers" } else { say "  $server does not answer"; $dead += $server; if ($hand -contains $server) { $byHand += $server } }
  }
}
$works = (nameResolves) -or (nameResolves 'www.cloudflare.com')
if (-not $works -and -not (internetAnswers)) { say 'The internet does not answer by address either, so DNS is not the cause.'; next 'Run Diagnose internet and network problems.'; exit 0 }
if ($byHand.Count -gt 0) { problem ('A DNS server that was set by hand does not answer: ' + ($byHand -join ', ') + '. A removed VPN or ad blocker often leaves one behind.') }
elseif (-not $works -and $alive -eq 0) { problem 'The DNS servers your router gives do not answer, although the internet works.' }
elseif (-not $works) { problem 'Website names cannot be looked up, although a DNS server answers.' }
elseif ($dead.Count -gt 0) { maybe ('One of the DNS servers does not answer, which can make pages slow to start: ' + ($dead -join ', ') + '.') }
else { good 'Website names are looked up and every DNS server answers.' }

checkService 'Dnscache'

# A name rule (NRPT) sends some or all names to one server. VPNs add them, and a removed one can leave its rule behind.
foreach ($rule in @(DnsClient\Get-DnsClientNrptRule -ErrorAction SilentlyContinue)) {
  $to = @($rule.NameServers | Microsoft.PowerShell.Core\Where-Object { $_ })
  if ($to.Count -eq 0) { continue }
  $names = $rule.Namespace -join ', '
  if (@($to | Microsoft.PowerShell.Core\Where-Object { tcpAnswers "$_" 53 1500 }).Count -gt 0) { say "Names under $names go to $($to -join ', '), which answers. A VPN usually sets this." }
  elseif ($rule.Namespace -contains '.') { problem "A leftover rule sends every website name to $($to -join ', '), which does not answer." }
  else { say "Names under $names go to $($to -join ', '), which does not answer now. That is normal while its VPN is off." }
}

$hosts = [IO.Path]::Combine($env:SystemRoot, 'System32\drivers\etc\hosts')
if ([IO.File]::Exists($hosts)) {
  $known = @([IO.File]::ReadAllLines($hosts) | Microsoft.PowerShell.Core\Where-Object { $_ -match '^\s*[0-9a-fA-F:.]+\s+.*\b(www\.)?(google|youtube|microsoft|windowsupdate|github|facebook|instagram|reddit|discord|steampowered)\.com\b' })
  if ($known.Count -gt 0) { maybe ('The hosts file overrides a well-known website: ' + $known[0].Trim()) }
}
finish
