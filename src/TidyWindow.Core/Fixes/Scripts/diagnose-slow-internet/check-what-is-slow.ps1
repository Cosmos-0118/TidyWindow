# Checks link speed, Wi-Fi band and signal, router vs internet latency and packet loss, DNS answer time,
# Windows TCP settings, active background downloads (Delivery Optimization / BITS) and VPN or proxy in the path.
# No speed test or test-file download is performed; nothing is changed.
#use net-diag, services, events

$up = @(adapters 'Up')
if ($up.Count -eq 0) {
  problem 'No Wi-Fi or Ethernet adapter is connected.'
  next 'Connect to a network first, or run Diagnose internet and network problems.'
  finish
}

$slowLayers = @()
function addLayer([string]$name) { if ($script:slowLayers -notcontains $name) { $script:slowLayers += $name } }

say '1. Link speed, Wi-Fi band and signal'
$gateways = @()
foreach ($a in $up) {
  $rxMbps = if ($a.ReceiveLinkSpeed) { [Math]::Round($a.ReceiveLinkSpeed / 1000000.0, 1) } else { 0 }
  $txMbps = if ($a.TransmitLinkSpeed) { [Math]::Round($a.TransmitLinkSpeed / 1000000.0, 1) } else { 0 }
  $isWifi = $a.PhysicalMediaType -like '*802.11*' -or $a.InterfaceDescription -match 'Wi-Fi|Wireless|WLAN|802\.11'
  say ('   ' + $a.Name + ' (' + $a.InterfaceDescription + '): ' + $rxMbps + ' Mbps down / ' + $txMbps + ' Mbps up')
  $cfg = adapterIpConfig $a
  foreach ($gw in @($cfg.IPv4DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })) { $gateways += $gw }
  if (-not $isWifi -and $rxMbps -gt 0 -and $rxMbps -le 100 -and $a.InterfaceDescription -match 'GbE|Gigabit|2\.5G|5G|10G|1000') {
    problem ($a.Name + ' is a gigabit adapter running at only ' + $rxMbps + ' Mbps, usually caused by a damaged cable, an old cable type called Cat5, or a 100 Mbps port.')
    next 'Try a Cat5e or Cat6 Ethernet cable or a different gigabit port on the router.'
    addLayer 'Ethernet cable or port'
  }
  if ($isWifi) {
    $sig = wifiSignal
    $phy = ''
    $ev8001 = @(recent 'Microsoft-Windows-WLAN-AutoConfig/Operational' 'Microsoft-Windows-WLAN-AutoConfig' @(8001) 30 5)
    foreach ($e in $ev8001) {
      $p = eventValue $e 'PHYType'
      if ($p) { $phy = $p; break }
    }
    # Match only the language-neutral IEEE band units (2.4 GHz / 5 GHz / 6 GHz), never translated labels.
    $band = ''
    try {
      $wlanOut = (& netsh.exe wlan show interfaces 2>$null) -join "`n"
      if ($wlanOut -match '\b(2\.4|5|6)\s*GHz\b') { $band = $Matches[1] + ' GHz' }
    } catch { }
    if (-not $band) {
      if ($phy -in '802.11b', '802.11g') { $band = '2.4 GHz' }
      elseif ($phy -in '802.11a', '802.11ac') { $band = '5 GHz' }
    }
    $details = @()
    if ($band) { $details += 'band ' + $band }
    if ($phy) { $details += 'mode ' + $phy }
    if ($sig) { $details += 'signal ' + $sig.Bars + ' of 5 bars' }
    if ($details.Count -gt 0) { say ('   Wi-Fi details: ' + ($details -join ', ')) }
    if ($sig -and $sig.Bars -le 1) {
      problem ('Wi-Fi signal is very weak (' + $sig.Bars + ' of 5 bars), which cuts throughput and causes lag spikes.')
      next 'Move closer to the router, remove obstructions, or switch to Ethernet.'
      addLayer 'Wi-Fi signal'
    } elseif ($sig -and $sig.Bars -eq 2) {
      maybe ('Wi-Fi signal is fair (' + $sig.Bars + ' of 5 bars), which can reduce top speed.')
    }
    if ($rxMbps -gt 0 -and $rxMbps -lt 50) {
      problem ('Wi-Fi link speed is very low (' + $rxMbps + ' Mbps).')
      next 'Move closer to the router, switch to the 5 GHz or 6 GHz band, or update the Wi-Fi driver.'
      addLayer 'Wi-Fi link'
    } elseif ($band -eq '2.4 GHz' -and $rxMbps -le 150) {
      maybe ('Wi-Fi is on the slower 2.4 GHz band (' + $rxMbps + ' Mbps). Connecting to 5 GHz or 6 GHz is usually much faster.')
    }
  }
}

say ''
say '2. Delay and packet loss: router vs internet'
# Run 6 pings to the router and 6 to 1.1.1.1 side by side with short pacing so the whole test takes about 1 to 2 seconds.
$routerRtts = @(); $inetRtts = @(); $sent = 6
$gw = if ($gateways.Count -gt 0) { $gateways[0] } else { '' }
$pRouter = [System.Net.NetworkInformation.Ping]::new()
$pInet = [System.Net.NetworkInformation.Ping]::new()
try {
  for ($i = 0; $i -lt $sent; $i++) {
    $tr = if ($gw) { $pRouter.SendPingAsync($gw, 1000) } else { $null }
    $ti = $pInet.SendPingAsync('1.1.1.1', 1500)
    $tasks = @($ti); if ($tr) { $tasks += $tr }
    try { [void][System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]$tasks, 1600) } catch { }
    if ($tr -and $tr.IsCompleted -and -not $tr.IsFaulted -and $tr.Result.Status -eq 'Success') { $routerRtts += [int]$tr.Result.RoundtripTime }
    if ($ti.IsCompleted -and -not $ti.IsFaulted -and $ti.Result.Status -eq 'Success') { $inetRtts += [int]$ti.Result.RoundtripTime }
    if ($i -lt ($sent - 1)) { Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds 120 }
  }
} finally { $pRouter.Dispose(); $pInet.Dispose() }

$rLoss = if ($gw) { [int][Math]::Round((($sent - $routerRtts.Count) * 100.0) / $sent) } else { -1 }
$rAvg = if ($routerRtts.Count -gt 0) { [int][Math]::Round(($routerRtts | Microsoft.PowerShell.Utility\Measure-Object -Average).Average) } else { -1 }
$rMax = if ($routerRtts.Count -gt 0) { [int]($routerRtts | Microsoft.PowerShell.Utility\Measure-Object -Maximum).Maximum } else { -1 }
$iLoss = [int][Math]::Round((($sent - $inetRtts.Count) * 100.0) / $sent)
$iAvg = if ($inetRtts.Count -gt 0) { [int][Math]::Round(($inetRtts | Microsoft.PowerShell.Utility\Measure-Object -Average).Average) } else { -1 }
$iMax = if ($inetRtts.Count -gt 0) { [int]($inetRtts | Microsoft.PowerShell.Utility\Measure-Object -Maximum).Maximum } else { -1 }

if ($gw) {
  if ($routerRtts.Count -gt 0) { say ('   Router (' + $gw + '): avg ' + $rAvg + ' ms, max ' + $rMax + ' ms, ' + $rLoss + '% loss') }
  else { say ('   Router (' + $gw + '): did not answer pings (some routers block ICMP)') }
}
if ($inetRtts.Count -gt 0) { say ('   Internet (1.1.1.1): avg ' + $iAvg + ' ms, max ' + $iMax + ' ms, ' + $iLoss + '% loss') }
else { say '   Internet (1.1.1.1): did not answer pings' }

$routerSlow = ($routerRtts.Count -gt 0) -and ($rLoss -ge 33 -or $rAvg -ge 25)
$inetSlow = ($inetRtts.Count -gt 0) -and ($iLoss -ge 33 -or $iAvg -ge 150)
if ($routerSlow) {
  problem ('Local connection to the router is slow or losing data (average delay ' + $rAvg + ' ms, ' + $rLoss + '% packet loss).')
  next 'Check the Wi-Fi signal or Ethernet cable, and restart the router.'
  addLayer 'local network (Wi-Fi, cable or router)'
} elseif ($inetSlow) {
  problem ('Your router responds quickly, but the internet connection beyond it is slow or losing data (average delay ' + $iAvg + ' ms, ' + $iLoss + '% packet loss).')
  next 'Disconnect any VPN, restart the modem and router, or check with your internet provider.'
  addLayer 'internet provider, modem or VPN'
} elseif ($inetRtts.Count -eq 0 -and -not (internetAnswers)) {
  problem 'The internet does not answer at all right now.'
  next 'Run Diagnose internet and network problems.'
  addLayer 'internet connection'
} elseif ($inetRtts.Count -gt 0) {
  good ('Router and internet delay look healthy (internet average delay ' + $iAvg + ' ms, ' + $iLoss + '% packet loss).')
}

say ''
say '3. DNS answer time'
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$sysDnsOk = nameResolves 'www.msftconnecttest.com'
$sw.Stop(); $sysMs = [int]$sw.ElapsedMilliseconds
$sw.Restart()
$cfDnsOk = nameResolves 'www.msftconnecttest.com' '1.1.1.1'
$sw.Stop(); $cfMs = [int]$sw.ElapsedMilliseconds
say ('   This PC DNS servers: ' + $(if ($sysDnsOk) { $sysMs.ToString() + ' ms' } else { 'did not answer' }))
say ('   Cloudflare DNS (1.1.1.1): ' + $(if ($cfDnsOk) { $cfMs.ToString() + ' ms' } else { 'did not answer' }))
if (-not $sysDnsOk) {
  problem 'The DNS servers this PC uses did not answer, which stops pages from loading.'
  next 'Run Fix DNS and websites not loading.'
  addLayer 'DNS'
} elseif ($sysMs -ge 250 -and $cfDnsOk -and $cfMs -lt 100) {
  problem ('Your DNS servers are slow (' + $sysMs + ' ms vs ' + $cfMs + ' ms for 1.1.1.1), which delays every new website.')
  next 'Run Fix DNS and websites not loading with the Cloudflare and Google DNS option.'
  addLayer 'DNS'
} else { good ('DNS responds promptly (' + $sysMs + ' ms).') }

say ''
say '4. Windows TCP settings'
$tcp = NetTCPIP\Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue
$off = NetTCPIP\Get-NetOffloadGlobalSetting -ErrorAction SilentlyContinue
$tcpBad = $false
if ($tcp) {
  say ('   Receive Window Auto-Tuning: ' + $tcp.AutoTuningLevelLocal)
  say ('   Window scaling heuristics: ' + $tcp.ScalingHeuristics)
  if ([int]$tcp.AutoTuningLevelLocal -ne 3) {
    $tcpBad = $true
    problem ('Receive Window Auto-Tuning is ' + $tcp.AutoTuningLevelLocal + ' instead of Normal, which caps download speed.')
  }
  if ([int]$tcp.ScalingHeuristics -ne 0) {
    $tcpBad = $true
    problem 'The TCP setting called window scaling heuristics is on, which can slow downloads.'
  }
}
if ($off) {
  say ('   Receive-Side Scaling (RSS): ' + $off.ReceiveSideScaling)
  if ([int]$off.ReceiveSideScaling -ne 1) {
    $tcpBad = $true
    problem 'Receive-Side Scaling (RSS, which spreads network work across processor cores) is turned off, which limits network speed on PCs with several cores.'
  }
}
if ($tcpBad) {
  next 'Run Restore normal download speed.'
  addLayer 'Windows TCP settings'
} else { good 'Windows auto-tuning and Receive-Side Scaling (RSS) are at their normal settings.' }

say ''
say '5. Background Windows downloads (Delivery Optimization and BITS)'
$bgBusy = $false
$doJobs = @(DeliveryOptimization\Get-DeliveryOptimizationStatus -WarningAction SilentlyContinue -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Downloading' })
if ($doJobs.Count -gt 0) {
  $bgBusy = $true
  maybe ('Windows is downloading ' + $doJobs.Count + ' update file(s) right now in the background (Delivery Optimization), which uses bandwidth.')
  addLayer 'background Windows downloads'
} else { say '   Delivery Optimization: no active downloads.' }
$bitsSvc = service 'BITS'
if ($bitsSvc -and $bitsSvc.Status -eq 'Running') {
  $bitsJobs = @(BitsTransfer\Get-BitsTransfer -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.JobState -eq 'Transferring' })
  if ($bitsJobs.Count -gt 0) {
    $bgBusy = $true
    maybe ('Windows BITS (background transfer service) is running ' + $bitsJobs.Count + ' background job(s) right now.')
    addLayer 'background Windows downloads'
  } else { say '   BITS: running, no active transfers for your account.' }
} else { say '   BITS: not running.' }

say ''
say '6. VPN or proxy in the path'
$routes = @(NetTCPIP\Get-NetRoute -AddressFamily IPv4 -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.DestinationPrefix -in '0.0.0.0/0', '0.0.0.0/1', '128.0.0.0/1' } | Microsoft.PowerShell.Utility\Sort-Object -Property @{ Expression = { $_.RouteMetric + $_.InterfaceMetric } })
$vpn = ''
foreach ($route in $routes) {
  $owner = NetAdapter\Get-NetAdapter -InterfaceIndex $route.ifIndex -ErrorAction SilentlyContinue
  if ($owner -and -not $owner.HardwareInterface -and ($route.DestinationPrefix -ne '0.0.0.0/0' -or $route -eq $routes[0])) { $vpn = $owner.Name; break }
}
if ($vpn) {
  maybe ('A VPN or virtual adapter (' + $vpn + ') carries your internet traffic, which adds delay and limits top speed.')
  addLayer 'VPN'
} else { say '   No VPN owns the default route.' }

$probeUri = [uri]'http://www.msftconnecttest.com/connecttest.txt'
$sysProxy = [System.Net.WebRequest]::GetSystemWebProxy().GetProxy($probeUri)
if ($sysProxy.AbsoluteUri -ne $probeUri.AbsoluteUri) {
  if (testProxyPort $sysProxy.Authority 2000) {
    maybe ('Traffic goes through proxy ' + $sysProxy.AbsoluteUri + ', which can slow browsing.')
    addLayer 'proxy'
  } else {
    problem ('Windows is set to use proxy ' + $sysProxy.AbsoluteUri + ', which does not respond.')
    next 'Run Turn off a stuck proxy.'
    addLayer 'proxy'
  }
} else { say '   No user proxy is set.' }
$wh = winHttpProxy
if ($wh) { maybe ('Windows services use a separate proxy (WinHTTP) ' + $wh + '.') }

say ''
say 'Verdict'
if ($slowLayers.Count -gt 0) {
  say ('Slowdown likely sits in: ' + ($slowLayers -join ', ') + '.')
} else {
  good 'Link speed, router, internet delay, DNS and Windows network settings all look healthy.'
}
finish
