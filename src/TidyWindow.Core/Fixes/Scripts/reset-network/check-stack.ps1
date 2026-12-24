# Inspects the network stack before resetting: lists fixed IPs, custom DNS, WinHTTP proxy and VPN adapters that may need re-entering,
# and looks for leftover Winsock entries and filter drivers of removed VPNs or antivirus. Nothing is changed.
#use net-diag, services

say 'Settings to note before a reset (nothing is saved automatically):'
$all = @(adapters)
$hasStatic = $false; $hasManualDns = $false
foreach ($adapter in $all) {
  $ipIf = NetTCPIP\Get-NetIPInterface -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue
  $cfg = adapterIpConfig $adapter
  if ($ipIf -and $ipIf.Dhcp -eq 'Disabled') {
    $ips = @($cfg.IPv4Address | Microsoft.PowerShell.Core\ForEach-Object { $_.IPAddress + '/' + $_.PrefixLength })
    $gws = @($cfg.IPv4DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })
    if ($ips.Count -gt 0) {
      $hasStatic = $true
      say ('  Fixed IP on ' + $adapter.Name + ': ' + ($ips -join ', ') + $(if ($gws.Count -gt 0) { ', gateway ' + ($gws -join ', ') } else { '' }) + ' (TCP/IP reset clears fixed IP addresses)')
    }
  }
  $hand = @(manualDns $adapter)
  if ($hand.Count -gt 0) {
    $hasManualDns = $true
    say ('  Custom DNS on ' + $adapter.Name + ': ' + ($hand -join ', ') + ' (cleared only if the custom DNS option is ticked)')
  }
}
if (-not $hasStatic) { say '  Fixed IP addresses: none on physical adapters.' }
if (-not $hasManualDns) { say '  Custom DNS servers: none on physical adapters.' }
$wh = winHttpProxy
if ($wh) { say ('  WinHTTP system proxy: ' + $wh + ' (cleared only if the system proxy option is ticked)') }
else { say '  WinHTTP system proxy: none.' }
say '  Browser/app user proxy: separate from the stack reset (use Turn off a stuck proxy to inspect or clear it).'

$vpns = @(NetAdapter\Get-NetAdapter -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { -not $_.HardwareInterface -and $_.InterfaceDescription -notmatch 'Kernel Debug|Loopback|Teredo|6to4|IP-HTTPS|WAN Miniport|Bluetooth' })
if ($vpns.Count -gt 0) {
  say ('  Virtual or VPN adapters present (may need repair or reinstall after a reset): ' + (($vpns | Microsoft.PowerShell.Core\ForEach-Object { $_.Name + ' (' + $_.InterfaceDescription + ')' }) -join '; '))
}

say ''
say 'Winsock catalog and third-party network filter drivers:'
$msWinsock = @('mswsock.dll', 'rsvpsp.dll', 'napinsp.dll', 'pnrpnsp.dll', 'nlaapi.dll', 'nlansp_c.dll', 'winrnr.dll', 'wshbth.dll', 'mdnsnsp.dll', 'wshtcpip.dll')
$seenDll = @{}
foreach ($cat in 'Protocol_Catalog9\Catalog_Entries64', 'Protocol_Catalog9\Catalog_Entries') {
  $base = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinSock2\Parameters\' + $cat
  foreach ($entry in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $base -ErrorAction SilentlyContinue)) {
    $b = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $entry.PSPath -Name PackedCatalogItem -ErrorAction SilentlyContinue).PackedCatalogItem
    if (-not $b -or $b.Length -lt 260) { continue }
    $rawPath = ([System.Text.Encoding]::ASCII.GetString($b, 0, 260) -split [char]0)[0].Trim()
    if (-not $rawPath -or $seenDll.ContainsKey($rawPath.ToLowerInvariant())) { continue }
    $seenDll[$rawPath.ToLowerInvariant()] = $true
    $expanded = [Environment]::ExpandEnvironmentVariables($rawPath)
    $leaf = [IO.Path]::GetFileName($expanded).ToLowerInvariant()
    if ($msWinsock -contains $leaf) { continue }
    if (-not [IO.File]::Exists($expanded)) {
      problem ('Leftover network add-on (Winsock/LSP entry) points to a missing file: ' + $rawPath + '. Resetting Winsock will remove it.')
    } else {
      maybe ('Third-party network add-on (Winsock provider) installed: ' + $rawPath + '.')
    }
  }
}
foreach ($cat in 'NameSpace_Catalog5\Catalog_Entries64', 'NameSpace_Catalog5\Catalog_Entries') {
  $base = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinSock2\Parameters\' + $cat
  foreach ($entry in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $base -ErrorAction SilentlyContinue)) {
    $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $entry.PSPath -ErrorAction SilentlyContinue
    $rawPath = [string]$p.LibraryPath
    if (-not $rawPath -or $seenDll.ContainsKey($rawPath.ToLowerInvariant())) { continue }
    $seenDll[$rawPath.ToLowerInvariant()] = $true
    $expanded = [Environment]::ExpandEnvironmentVariables($rawPath)
    $leaf = [IO.Path]::GetFileName($expanded).ToLowerInvariant()
    if ($msWinsock -contains $leaf) { continue }
    if (-not [IO.File]::Exists($expanded)) {
      problem ('Leftover network add-on (Winsock namespace provider) points to a missing file: ' + $rawPath + ' (' + $p.DisplayString + ').')
    } else {
      maybe ('Third-party network add-on (Winsock namespace provider) installed: ' + $rawPath + '.')
    }
  }
}

$filterRoot = 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e974-e325-11ce-bfc1-08002be10318}'
$thirdPartyFilters = 0
foreach ($fk in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $filterRoot -ErrorAction SilentlyContinue)) {
  $fp = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $fk.PSPath -ErrorAction SilentlyContinue
  $cid = [string]$fp.ComponentId
  if (-not $cid -or $cid -match '^(ms|vms|nt)_') { continue }
  $thirdPartyFilters++
  $desc = if ($fp.Description -and -not $fp.Description.StartsWith('@')) { [string]$fp.Description } else { $cid }
  $ndi = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath (Microsoft.PowerShell.Management\Join-Path $fk.PSPath 'Ndi') -ErrorAction SilentlyContinue
  $svcName = if ($ndi -and $ndi.Service) { [string]$ndi.Service } else { '' }
  $missingDriver = $false
  if ($svcName) {
    $svcKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Services\' + $svcName) -ErrorAction SilentlyContinue
    if (-not $svcKey) { $missingDriver = $true }
    elseif ($svcKey.ImagePath) {
      $img = ([string]$svcKey.ImagePath).Trim('"')
      if ($img -match '^\\SystemRoot\\') { $img = $env:SystemRoot + '\' + $img.Substring(12) }
      elseif ($img -match '^system32\\') { $img = $env:SystemRoot + '\' + $img }
      elseif ($img -match '^\\\?\?\\') { $img = $img.Substring(4) }
      if (-not [IO.File]::Exists($img)) { $missingDriver = $true }
    }
  }
  if ($missingDriver) {
    blocked ('A removed VPN or antivirus left its network filter behind: ' + $desc + '.')
    next ('A reset does not remove ' + $desc + '. Install that program again and uninstall it properly, or remove it in the properties of the network adapter.')
  } else {
    say ('  Third-party network filter driver: ' + $desc + $(if ($svcName) { ' (' + $svcName + ')' } else { '' }))
  }
}
if ($thirdPartyFilters -eq 0) { say '  No third-party network filter drivers found.' }

say ''
say 'Core services and connectivity:'
foreach ($name in @(coreServices)) {
  $s = service $name
  if (-not $s) { continue }
  if ($s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') 'enable' }
  elseif ($s.StartType -eq 'Automatic' -and $s.Status -ne 'Running') { problem ($s.DisplayName + ' should be running but is stopped.') 'enable' }
}

$up = @(adapters 'Up')
$online = $false; $dnsOk = $false
if ($up.Count -gt 0) {
  $online = internetAnswers
  if ($online) { $dnsOk = (nameResolves 'www.msftconnecttest.com') -or (nameResolves 'www.cloudflare.com') }
}
if ($up.Count -gt 0 -and -not $online) {
  problem 'A network adapter is connected, but the internet does not answer. Resetting the network may help if Refresh did not.'
} elseif ($online -and -not $dnsOk) {
  maybe 'The internet works, but website name lookup failed. Try Fix DNS and websites not loading before resetting the whole network.'
}

if ($script:wrong -eq 0) {
  good 'The network settings look healthy and no broken Winsock or filter leftovers were found, so a reset may not help.'
}
finish
