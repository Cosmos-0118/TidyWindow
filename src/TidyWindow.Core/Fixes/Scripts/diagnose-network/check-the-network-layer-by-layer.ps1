# Checks network adapters, Wi-Fi signal, core services, IPv4/IPv6 addresses, routing, VPN kill switches, proxy, captive portals,
# clock skew, MTU, packet loss and DNS layer by layer, and names the exact fix to run. Nothing is changed.
#use net-diag, services

$ifBase = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\'
$nextList = @()
function addNext([string]$t) { if ($script:nextList -notcontains $t) { $script:nextList += $t } }

say '1. Network adapters and Airplane Mode'
$all = @(adapters)
$up = @(); $off = @()
foreach ($a in $all) {
  say ('   ' + $a.Name + ' (' + $a.InterfaceDescription + '): ' + $a.Status + ', ' + $a.LinkSpeed)
  if ($a.Status -eq 'Up') { $up += $a } elseif ($a.Status -eq 'Disabled') { $off += $a }
}
if ($all.Count -eq 0) {
  say '   No Wi-Fi or Ethernet adapter is listed.'
  problem 'Windows lists no Wi-Fi or Ethernet adapter.'
  addNext 'Check Device Manager for a missing network driver, or run Restart devices with problems.'
}
foreach ($a in $off) {
  if ($up.Count -gt 0) { say ('   ' + $a.Name + ' is switched off, but another adapter is connected.'); continue }
  blocked ($a.Name + ' is turned off.')
  addNext 'Run Refresh the network connection with the option to turn on network adapters.'
}
if (airplaneMode) {
  say '   Airplane Mode is on.'
  blocked 'Airplane Mode is on, which switches Wi-Fi off.'
  addNext 'Turn Airplane Mode off in Settings > Network & internet > Airplane mode.'
} else { say '   Airplane Mode is off.' }

foreach ($dev in @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue)) {
  if ($dev.InstanceId -notmatch '^(PCI|USB|SD|ACPI)\\' -or [int]$dev.ConfigManagerErrorCode -in 0, 22) { continue }
  $n = if ($dev.FriendlyName) { $dev.FriendlyName } else { $dev.InstanceId }
  say ('   ' + $n + ' reports: ' + $dev.ProblemDescription)
  problem ($n + ' reports a hardware or driver problem (code ' + [int]$dev.ConfigManagerErrorCode + ').')
  addNext 'Run Refresh the network connection with the option to turn on network adapters.'
}
if ($all.Count -gt 0 -and $up.Count -eq 0 -and $script:wrong -eq 0) {
  problem 'No Wi-Fi or Ethernet adapter is connected.'
  addNext 'Plug in the Ethernet cable or join a Wi-Fi network.'
}

if (@(wifiAdapters 'Up').Count -gt 0) {
  $sig = wifiSignal
  if ($sig) {
    say ('   Wi-Fi signal' + $(if ($sig.Ssid) { ' (' + $sig.Ssid + ')' } else { '' }) + ': ' + $sig.Bars + ' of 5 bars')
    if ($sig.Bars -le 1) {
      problem ('Wi-Fi signal is very weak (' + $sig.Bars + ' of 5 bars), which causes drops and timeouts.')
      addNext 'Move closer to the router, change the Wi-Fi band (2.4 GHz or 5 GHz), or run Find out why the internet is slow.'
    } elseif ($sig.Bars -eq 2) {
      maybe ('Wi-Fi signal is weak (' + $sig.Bars + ' of 5 bars). Moving closer to the router may improve stability.')
    }
  }
}

say ''
say '2. Core network services'
foreach ($name in @(coreServices) + 'Dnscache', 'nsi', 'BFE', 'MpsSvc') {
  $s = service $name
  if (-not $s) { say ('   ' + $name + ': not on this PC'); continue }
  say ('   ' + $s.DisplayName + ' (' + $name + '): ' + $s.Status + ', startup ' + $s.StartType)
  if ($s.StartType -eq 'Disabled') {
    problem ($s.DisplayName + ' is turned off, so Windows cannot start it.')
    if ($name -in 'Dhcp', 'NlaSvc', 'WlanSvc', 'Wcmsvc') { addNext 'Run Refresh the network connection with the option to turn core network services on.' }
    else { addNext ('Turn ' + $s.DisplayName + ' on in Services (services.msc), then restart Windows.') }
  } elseif ($s.StartType -eq 'Automatic' -and $s.Status -ne 'Running') {
    problem ($s.DisplayName + ' should be running but is stopped.')
    if ($name -in 'Dhcp', 'NlaSvc', 'WlanSvc', 'Wcmsvc') { addNext 'Run Refresh the network connection with the option to turn core network services on.' }
    else { addNext ('Restart Windows so ' + $s.DisplayName + ' starts again.') }
  }
}

say ''
say '3. Address, router and DNS'
$gateways = @(); $noIpv4 = $false; $hasV6 = $false; $hasV6Gw = $false; $gwAdapters = @(); $badMtu = $false
foreach ($a in $up) {
  $cfg = adapterIpConfig $a
  $v4 = @($cfg.IPv4Address.IPAddress | Microsoft.PowerShell.Core\Where-Object { $_ })
  $v6 = @($cfg.IPv6Address.IPAddress | Microsoft.PowerShell.Core\Where-Object { $_ })
  $v6g = @(); foreach ($x in $v6) { if ($x -notlike 'fe80:*' -and $x -ne '::1') { $v6g += $x } }
  $gws = @($cfg.IPv4DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })
  $gws6 = @($cfg.IPv6DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })
  if ($v6g.Count -gt 0) { $hasV6 = $true }; if ($gws6.Count -gt 0) { $hasV6Gw = $true }
  $dns = @((DnsClient\Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses | Microsoft.PowerShell.Utility\Select-Object -Unique)
  $dns6 = @((DnsClient\Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue).ServerAddresses | Microsoft.PowerShell.Core\Where-Object { $_ -and $_ -notlike 'fec0:*' } | Microsoft.PowerShell.Utility\Select-Object -Unique)
  $ipIf = NetTCPIP\Get-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue
  $how = if ($ipIf -and $ipIf.Dhcp -eq 'Enabled') { 'from the router (DHCP)' } else { 'set by hand' }
  $mtu = if ($ipIf -and $ipIf.NlMtu) { [int]$ipIf.NlMtu } else { 0 }
  $st = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($ifBase + $a.InterfaceGuid) -ErrorAction SilentlyContinue
  $custom = if ($st -and $st.NameServer) { ' (set by hand: ' + $st.NameServer + ')' } else { '' }
  say ('   ' + $a.Name)
  say ('     IPv4: ' + ($v4 -join ', ') + ', ' + $how + $(if ($mtu -gt 0) { ', MTU ' + $mtu } else { '' }))
  if ($v6.Count -gt 0) { say ('     IPv6: ' + ($v6 -join ', ')) }
  say ('     Router: ' + ($gws -join ', '))
  say ('     DNS: ' + (($dns + $dns6) -join ', ') + $custom)
  foreach ($r in $gws) { $gateways += $r }
  if ($gws.Count -gt 0) { $gwAdapters += $a.Name }
  $realV4 = @(); foreach ($x in $v4) { if (-not $x.StartsWith('169.254.')) { $realV4 += $x } }
  if ($realV4.Count -eq 0) {
    $noIpv4 = $true
    if ($v6g.Count -gt 0 -and $gws6.Count -gt 0) {
      problem ($a.Name + ' has IPv6 only and no working IPv4 address, so IPv4-only websites and apps will fail.')
      addNext 'Run Refresh the network connection, and check that IPv4 DHCP is enabled on the router.'
    } else {
      problem ($a.Name + ' has no real IPv4 address (' + ($v4 -join ', ') + '), which means the router did not answer.')
      addNext 'Run Refresh the network connection.'
    }
  } elseif ($gws.Count -eq 0) {
    $noIpv4 = $true
    problem ($a.Name + ' has an IPv4 address but no router (default gateway).')
    addNext 'Run Refresh the network connection. If the address is set by hand, check its gateway.'
  }
  $loopDns = $false
  foreach ($d in $dns) { if ($d -like '127.*' -or $d -eq '0.0.0.0') { $loopDns = $true } }
  if (($dns + $dns6).Count -eq 0) {
    problem ($a.Name + ' has no DNS server, so website names cannot be looked up.')
    addNext 'Run Fix DNS and websites not loading.'
  } elseif ($loopDns -or $dns6 -contains '::1') {
    problem ($a.Name + ' sends DNS questions to this PC itself, which a removed VPN or ad blocker often leaves behind.')
    addNext 'Run Fix DNS and websites not loading.'
  }
  if ($mtu -gt 0 -and ($mtu -lt 1280 -or $mtu -gt 1500)) {
    $badMtu = $true
    maybe ($a.Name + ' uses an unusual packet size (MTU ' + $mtu + ', normally 1500), which can break websites or downloads.')
    addNext 'Run Reset the network stack if pages hang or load halfway.'
  }
}
if ($up.Count -eq 0) { say '   No adapter is connected.' }
if ($gwAdapters.Count -ge 2) {
  maybe ('Two physical adapters are connected with routers at once (' + ($gwAdapters -join ', ') + '), which can cause competing routes.')
}

say ''
say '4. VPN and virtual adapters, and who owns the default route'
$virt = @(NetAdapter\Get-NetAdapter -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' -and -not $_.HardwareInterface })
foreach ($a in $virt) { say ('   ' + $a.Name + ' (' + $a.InterfaceDescription + ') is up') }
if ($virt.Count -eq 0) { say '   No VPN or virtual adapter is up.' }
$routes = @(NetTCPIP\Get-NetRoute -AddressFamily IPv4 -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.DestinationPrefix -in '0.0.0.0/0', '0.0.0.0/1', '128.0.0.0/1' } | Microsoft.PowerShell.Utility\Sort-Object -Property @{ Expression = { $_.RouteMetric + $_.InterfaceMetric } })
$vpn = ''; $killSwitch = $false
foreach ($route in $routes) {
  $owner = NetAdapter\Get-NetAdapter -InterfaceIndex $route.ifIndex -ErrorAction SilentlyContinue
  $oName = if ($owner) { $owner.Name } else { 'interface ' + $route.ifIndex }
  $oState = if ($owner) { $owner.Status } else { 'missing' }
  say ('   ' + $route.DestinationPrefix + ' via ' + $route.NextHop + ' on ' + $oName + ' (' + $oState + ', metric ' + ($route.RouteMetric + $route.InterfaceMetric) + ')')
  if ($owner -and $owner.Status -ne 'Up') {
    $killSwitch = $true
    problem ('A default route belongs to ' + $oName + ', which is ' + $owner.Status + '. This looks like a leftover VPN kill switch blocking traffic.')
    addNext 'Open or uninstall the VPN app to turn off its kill switch, or run Reset the network stack.'
  } elseif ($owner -and -not $owner.HardwareInterface -and ($route.DestinationPrefix -ne '0.0.0.0/0' -or $route -eq $routes[0])) { $vpn = $oName }
}
if ($routes.Count -eq 0 -and -not $hasV6Gw) {
  say '   No default route is set, so this PC has no way out of the local network.'
  problem 'There is no default route out of the local network.'
  addNext 'Run Refresh the network connection.'
}
if ($vpn) { maybe ('A VPN or virtual adapter (' + $vpn + ') carries your internet traffic. Disconnect it if sites fail.') }

say ''
say '5. Proxy, policies and hosts file'
$probeUri = [uri]'http://www.msftconnecttest.com/connecttest.txt'
$sysProxy = [System.Net.WebRequest]::GetSystemWebProxy().GetProxy($probeUri)
$proxyDead = $false
if ($sysProxy.AbsoluteUri -ne $probeUri.AbsoluteUri) {
  if (testProxyPort $sysProxy.Authority 2000) {
    say ('   Apps using Windows proxy settings go through ' + $sysProxy.AbsoluteUri + ' (answers)')
    maybe ('A proxy is set (' + $sysProxy.AbsoluteUri + ') and responds on its port. Ignore if you use it on purpose.')
  } else {
    $proxyDead = $true
    say ('   Apps using Windows proxy settings go through ' + $sysProxy.AbsoluteUri + ' (does not answer)')
    problem ('Windows is set to use a proxy (' + $sysProxy.AbsoluteUri + ') that does not answer on its port.')
    addNext 'Run Turn off a stuck proxy.'
  }
} else { say '   Apps using Windows proxy settings connect directly.' }

foreach ($pol in @(proxyPolicies @('HKLM', 'HKCU'))) {
  say ('   A policy in ' + $pol.Hive + ' sets a proxy: ' + ($pol.Server + ' ' + $pol.Pac).Trim())
  maybe ('A group policy in ' + $pol.Hive + ' forces a proxy. Turn off a stuck proxy cannot remove a policy.')
}
foreach ($v in 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY') {
  $val = [Environment]::GetEnvironmentVariable($v)
  if ($val) { say ('   ' + $v + ' is set to ' + $val + ' (git, npm and pip use it)') }
}
$wh = winHttpProxy
if ($wh) {
  say ('   WinHTTP proxy for Windows services: ' + $wh)
  if (testProxyPort $wh 2000) { maybe ('Windows services use WinHTTP proxy ' + $wh + '.') }
  else {
    problem ('The WinHTTP proxy for Windows services (' + $wh + ') does not answer on its port.')
    addNext 'Run Reset the network stack with the system proxy option.'
  }
}
$hostsPath = $env:SystemRoot + '\System32\drivers\etc\hosts'
$entries = @()
if ([IO.File]::Exists($hostsPath)) {
  foreach ($line in [IO.File]::ReadAllLines($hostsPath)) { $t = $line.Trim(); if ($t.Length -gt 0 -and -not $t.StartsWith('#')) { $entries += $t } }
}
if ($entries.Count -eq 0) { say '   The hosts file has no custom entries.' }
else {
  say ('   The hosts file has ' + $entries.Count + ' custom entr' + $(if ($entries.Count -eq 1) { 'y' } else { 'ies' }) + ':')
  foreach ($e in @($entries | Microsoft.PowerShell.Utility\Select-Object -First 15)) { say ('     ' + $e) }
  maybe 'The hosts file has custom entries that override DNS for those names.'
}

say ''
say '6. Live tests'
$c1 = [System.Net.Sockets.TcpClient]::new(); $t1 = $c1.ConnectAsync('1.1.1.1', 443)
$c2 = [System.Net.Sockets.TcpClient]::new(); $t2 = $c2.ConnectAsync('8.8.8.8', 443)
$c6 = $null; $t6 = $null
if ($hasV6) { $c6 = [System.Net.Sockets.TcpClient]::new([System.Net.Sockets.AddressFamily]::InterNetworkV6); $t6 = $c6.ConnectAsync('2606:4700:4700::1111', 443) }
$httpReq = [System.Net.HttpWebRequest][System.Net.WebRequest]::Create('http://www.msftconnecttest.com/connecttest.txt')
$httpReq.Timeout = 4000; $httpReq.ReadWriteTimeout = 4000; $httpReq.AllowAutoRedirect = $false
$httpReq.Proxy = [System.Net.WebRequest]::GetSystemWebProxy()
$httpTask = $null; try { $httpTask = $httpReq.GetResponseAsync() } catch { }

$rStats = $null
if ($gateways.Count -gt 0) {
  $rStats = pingStats $gateways[0] 8 500
  if ($rStats.Received -gt 0) {
    say ('   Router ' + $gateways[0] + ': ' + $rStats.Received + '/8 pings, avg ' + $rStats.AvgMs + ' ms, ' + $rStats.LossPct + '% loss')
    if ($rStats.LossPct -gt 0 -and $rStats.LossPct -lt 25) { say '   One lost ping is normal, above all over Wi-Fi.' }
    if ($rStats.LossPct -ge 25) {
      problem ('Packet loss to the router (' + $rStats.LossPct + '% lost), causing dropouts and broken pages.')
      addNext 'Check the Ethernet cable or Wi-Fi signal, restart the router, or run Find out why the internet is slow.'
    }
  } else { say ('   Router ' + $gateways[0] + ': does not answer pings (some routers ignore pings)') }
} else { say '   No router address to test.' }

$wl = @($t1, $t2); if ($t6) { $wl += $t6 }
try { [void][System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]$wl, 3000) } catch { }
$cfOk = $t1.IsCompleted -and -not $t1.IsFaulted -and $c1.Connected
$ggOk = $t2.IsCompleted -and -not $t2.IsFaulted -and $c2.Connected
$v6Ok = [bool]($t6 -and $t6.IsCompleted -and -not $t6.IsFaulted -and $c6.Connected)
$c1.Dispose(); $c2.Dispose(); if ($c6) { $c6.Dispose() }
$reachable = [bool]($cfOk -or $ggOk)
say ('   Internet IPv4 1.1.1.1:443 ' + $(if ($cfOk) { 'works' } else { 'no answer' }) + '; 8.8.8.8:443 ' + $(if ($ggOk) { 'works' } else { 'no answer' }))
if ($hasV6) { say ('   Internet IPv6 2606:4700:4700::1111:443: ' + $(if ($v6Ok) { 'works' } else { 'no answer' })) }
if (-not $reachable -and $v6Ok) {
  problem 'IPv6 reaches the internet, but IPv4 does not. Many websites and apps only work over IPv4.'
  addNext 'Run Refresh the network connection, or restart the router.'
}

$sysOk = $false; $sysWhy = ''
try { $sysOk = @(DnsClient\Resolve-DnsName -Name 'www.msftconnecttest.com' -Type A -DnsOnly -NoHostsFile -QuickTimeout -ErrorAction Stop).Count -gt 0 } catch { $sysWhy = reason $_ }
$dirOk = nameResolves 'www.msftconnecttest.com' '1.1.1.1'
say ('   DNS with this PC servers: ' + $(if ($sysOk) { 'resolve' } else { 'failed (' + $sysWhy + ')' }) + '; with 1.1.1.1: ' + $(if ($dirOk) { 'resolve' } else { 'failed' }))

$captive = $false; $clockBad = $false
if ($httpTask) {
  try { [void]$httpTask.Wait(3500) } catch { }
  $resp = $null
  if ($httpTask.IsCompleted -and -not $httpTask.IsFaulted -and -not $httpTask.IsCanceled) { $resp = [System.Net.HttpWebResponse]$httpTask.Result }
  elseif ($httpTask.IsFaulted -and $httpTask.Exception.InnerException -is [System.Net.WebException] -and $httpTask.Exception.InnerException.Response) { $resp = [System.Net.HttpWebResponse]$httpTask.Exception.InnerException.Response }
  else { try { $httpReq.Abort() } catch { } }
  if ($resp) {
    try {
      $code = [int]$resp.StatusCode; $sr = [IO.StreamReader]::new($resp.GetResponseStream())
      $body = ''; try { $raw = $sr.ReadToEnd(); if ($raw.Length -gt 256) { $raw = $raw.Substring(0, 256) }; $body = $raw.Trim() } finally { $sr.Dispose() }
      if ($code -ge 300 -and $code -lt 400) {
        $captive = $true
        say ('   Captive portal: redirected (' + $code + ') to ' + $resp.Headers['Location'])
        problem 'A sign-in page (captive portal) is intercepting web traffic on this network.'
        addNext 'Open a web browser and complete the Wi-Fi sign-in page (such as a hotel, airport or cafe login).'
      } elseif ($code -eq 200 -and $body -ne 'Microsoft Connect Test') {
        $captive = $true
        say '   Captive portal: unexpected response body instead of Microsoft Connect Test'
        problem 'A sign-in page or network filter is replacing web pages (captive portal).'
        addNext 'Open a web browser and sign in to the network portal.'
      } elseif ($code -eq 200) {
        say '   Captive portal: none (Microsoft Connect Test answered cleanly)'
        $dh = $resp.Headers['Date']
        if ($dh) {
          try {
            $skew = [int][Math]::Round([Math]::Abs(([DateTime]::UtcNow - [DateTimeOffset]::Parse($dh).UtcDateTime).TotalMinutes))
            if ($skew -gt 10) {
              $clockBad = $true
              problem ('This PC clock is off by about ' + $skew + ' minutes, which breaks secure HTTPS websites (TLS certificate errors).')
              addNext 'Run Fix the clock.'
            } else { say '   System clock: matches internet time' }
          } catch { }
        }
      }
    } finally { $resp.Close() }
  }
}

if ($reachable -and -not $badMtu) {
  $p = [System.Net.NetworkInformation.Ping]::new()
  try {
    if ($p.Send('1.1.1.1', 1500, [byte[]]::new(32), [System.Net.NetworkInformation.PingOptions]::new(64, $false)).Status -eq 'Success') {
      $big = $p.Send('1.1.1.1', 1500, [byte[]]::new(1400), [System.Net.NetworkInformation.PingOptions]::new(64, $true))
      if ($big.Status -ne 'Success') { $big = $p.Send('1.1.1.1', 1500, [byte[]]::new(1400), [System.Net.NetworkInformation.PingOptions]::new(64, $true)) }
      if ($big.Status -ne 'Success' -and $vpn) { say '   MTU path check: large packets do not fit, which is normal through a VPN' }
      elseif ($big.Status -ne 'Success') {
        maybe ('Large packets do not get through, which can make websites hang or load halfway (MTU, ' + $big.Status + ').')
        addNext 'Disconnect any VPN, check the router MTU setting, or run Reset the network stack.'
      } else { say '   MTU path check: large packets pass cleanly' }
    }
  } catch { } finally { $p.Dispose() }
}

say ''
say 'Verdict'
if ($up.Count -eq 0) { say 'Layer 1: this PC is not connected to any network.' }
elseif ($killSwitch) { say 'Layer 4: a leftover VPN route on a disconnected adapter is blocking internet traffic.' }
elseif ($noIpv4) { say 'Layer 3: the router did not give this PC a working IPv4 address.' }
elseif (-not $reachable -and $rStats -and $rStats.Received -eq 0) {
  problem 'This PC cannot reach its own router or the internet.'
  addNext 'Check the Ethernet cable or Wi-Fi signal, then restart the router, or run Refresh the network connection.'
} elseif (-not $reachable) {
  problem 'The router is reachable, but the internet does not answer.'
  if ($vpn) { addNext 'Disconnect the VPN, or remove its leftover adapter in Settings > Network & internet > Advanced network settings.' }
  addNext 'Restart the router and modem, and contact your internet provider if it continues.'
} elseif (-not $sysOk -and $dirOk) {
  problem 'The internet works, but this PC DNS servers do not answer.'
  addNext 'Run Fix DNS and websites not loading.'
} elseif (-not $sysOk) {
  problem 'The internet works, but no DNS server responds, not even 1.1.1.1.'
  addNext 'Run Fix DNS and websites not loading with the Cloudflare and Google DNS option, or disconnect any VPN.'
} elseif ($captive) { say 'Layer 6: the connection is held behind a captive portal sign-in page.' }
elseif ($clockBad) { say 'Layer 6: the connection works, but the wrong system clock will break HTTPS websites.' }
elseif ($proxyDead) { say 'Layer 5: the internet and DNS work, but a dead proxy blocks apps and browsers.' }
elseif ($gwAdapters.Count -ge 2 -and $script:wrong -gt 0) {
  problem ('Two physical adapters (' + ($gwAdapters -join ', ') + ') are connected at once and may be fighting over routes.')
  addNext 'Unplug Ethernet or disconnect Wi-Fi so Windows routes through one adapter.'
} elseif ($script:wrong -eq 0) {
  good 'The connection works: adapters, services, router, internet, clock and DNS all passed.'
}

foreach ($n in $nextList) { next $n }
finish
