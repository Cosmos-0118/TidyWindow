# Checks physical network adapters, core network services, IPv4 address and gateway, internet reachability and DNS resolution.
# Virtual and VPN adapters are ignored; nothing is changed.
#use net-diag, services, devices

foreach ($name in @(coreServices)) {
  $s = service $name
  if (-not $s) { continue }
  if ($s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') 'enable-services' }
  elseif ($s.StartType -eq 'Automatic' -and $s.Status -ne 'Running') { problem ($s.DisplayName + ' should be running but is stopped.') 'enable-services' }
}

$all = @(adapters)
$up = @($all | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' })
$off = @($all | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Disabled' })
$brokenNet = @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -match '^(PCI|USB|SD|ACPI)\\' -and [int]$_.ConfigManagerErrorCode -notin 0, 22 })
foreach ($dev in $brokenNet) {
  problem ((deviceName $dev) + ' has a hardware or driver problem (code ' + [int]$dev.ConfigManagerErrorCode + ').') 'enable-adapters'
}

if ($up.Count -eq 0) {
  if (airplaneMode) {
    blocked 'Airplane Mode is on, which switches Wi-Fi off.'
    next 'Turn Airplane Mode off in Settings > Network & internet > Airplane mode, then run this again.'
  } elseif ($off.Count -gt 0) {
    blocked ((($off | Microsoft.PowerShell.Core\ForEach-Object { $_.Name }) -join ', ') + ' is turned off, so this PC is not connected to a network.') 'enable-adapters'
  } else {
    blocked 'This PC is not connected to a network.'
    next 'Check the Ethernet cable or join a Wi-Fi network.'
  }
  finish
}

$badIp = @(); $noGw = @()
foreach ($adapter in $up) {
  $config = adapterIpConfig $adapter
  $real = @($config.IPv4Address.IPAddress | Microsoft.PowerShell.Core\Where-Object { $_ -and -not $_.StartsWith('169.254.') })
  $routers = @($config.IPv4DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })
  $ipIf = NetTCPIP\Get-NetIPInterface -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue
  $mode = if ($ipIf -and $ipIf.Dhcp -eq 'Enabled') { 'DHCP' } else { 'fixed IP (kept)' }
  if ($real.Count -gt 0) {
    $line = $adapter.Name + ': ' + ($real -join ', ') + ' (' + $mode + ')'
    if ($routers.Count -gt 0) { $line += ', router ' + ($routers -join ', ') } else { $line += ', no router listed'; $noGw += $adapter.Name }
    say $line
  } else { $badIp += $adapter.Name }
}
if ($off.Count -gt 0) {
  maybe ((($off | Microsoft.PowerShell.Core\ForEach-Object { $_.Name }) -join ', ') + ' is turned off.') 'enable-adapters'
}
if ($badIp.Count -gt 0) {
  problem (($badIp -join ', ') + ' only has a 169.254 address that Windows gave itself, which means the router did not answer.')
  next 'Check that the router is on and that this PC is joined to the right network.'
  finish
}
if ($noGw.Count -gt 0 -and $noGw.Count -eq $up.Count) {
  problem (($noGw -join ', ') + ' has an IP address but no route to the router (default gateway).')
  next 'If the IP address is set by hand, check its router (gateway) setting.'
  finish
}

if (-not (internetAnswers)) {
  problem 'The router gave this PC an address, but the internet does not answer.'
  next 'Restart the router and modem, disconnect any VPN, or run Diagnose internet and network problems.'
  finish
}

$resolved = (nameResolves 'www.msftconnecttest.com') -or (nameResolves 'www.cloudflare.com')
if (-not $resolved) {
  if (nameResolves 'www.msftconnecttest.com' '1.1.1.1') {
    problem 'The internet works, but the DNS servers (which look up website names) this PC uses do not answer.'
    next 'Run Fix DNS and websites not loading.'
  } else {
    problem 'The internet works, but website names cannot be looked up, even with the 1.1.1.1 DNS server.'
    next 'Run Fix DNS and websites not loading with the Cloudflare and Google DNS option, or disconnect any VPN.'
  }
  finish
}

if ($script:wrong -eq 0) {
  good 'The router answered, the internet is reachable and website names can be looked up.'
}
finish
