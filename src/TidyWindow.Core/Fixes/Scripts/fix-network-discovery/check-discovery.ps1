# Checks the network profile (Public vs Private), discovery services, Windows Firewall Network Discovery group (read only),
# local subnet peers, and Windows 11 24H2 SMB guest access and SMB signing settings and event logs. Nothing is changed.
#use net-diag, services, events

$networks = @(NetConnection\Get-NetConnectionProfile -ErrorAction SilentlyContinue)
if ($networks.Count -eq 0) {
  problem 'Windows does not list any connected network.'
  next 'Connect to your home or office network first.'
  finish
}

$public = 0; $private = 0
foreach ($network in $networks) {
  say ($network.Name + ' (' + $network.InterfaceAlias + '): ' + $network.NetworkCategory)
  if ($network.NetworkCategory -eq 'Public') { $public++ }
  if ($network.NetworkCategory -eq 'Private') { $private++ }
}
if ($public -gt 0) {
  problem 'A connected network is set to Public, so Windows hides this PC and does not look for other PCs or NAS devices.' 'private'
  next 'For a trusted home or office network, tick the option to make a Public network Private (or change it in Settings > Network & internet).'
}

foreach ($name in 'Dnscache', 'fdPHost', 'FDResPub', 'SSDPSRV', 'upnphost') {
  $s = service $name
  if (-not $s) { say ($name + ' is not on this PC.'); continue }
  say ($s.DisplayName + ' (' + $name + '): ' + $s.Status + ', startup ' + $s.StartType)
  if ($s.StartType -eq 'Disabled') {
    if ($name -eq 'Dnscache') {
      problem ($s.DisplayName + ' is turned off, so Windows cannot start it.')
      next 'Turn DNS Client back on in Services (services.msc) and restart Windows.'
    } else {
      problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') 'enable'
    }
  } elseif ($s.Status -ne 'Running' -and $name -in 'Dnscache', 'fdPHost', 'FDResPub') {
    problem ($s.DisplayName + ' is not running, so other PCs and shared folders cannot be found.')
  } elseif ($s.Status -ne 'Running') {
    maybe ($s.DisplayName + ' is stopped; starting it helps discover NAS boxes, TVs and media players.')
  }
}

if ($private -gt 0) {
  $rules = @(NetSecurity\Get-NetFirewallRule -Group '@FirewallAPI.dll,-32752' -Direction Inbound -Enabled True -ErrorAction SilentlyContinue)
  $forPrivate = @($rules | Microsoft.PowerShell.Core\Where-Object { $_.Profile.ToString() -match 'Private|Any' }).Count
  if ($forPrivate -eq 0) {
    problem 'Windows Firewall has network discovery turned off for Private networks, so other PCs cannot see this one.'
    next 'Turn on Network discovery in Settings > Network & internet > Advanced network settings > Advanced sharing settings. This fix never changes firewall rules.'
  } else { say 'Windows Firewall allows Network discovery on Private networks.' }
}

# Check whether any peer devices other than the router are visible on the local network (helps spot guest Wi-Fi client isolation).
$up = @(adapters 'Up')
$gateways = @()
foreach ($a in $up) {
  $cfg = adapterIpConfig $a
  foreach ($gw in @($cfg.IPv4DefaultGateway.NextHop | Microsoft.PowerShell.Core\Where-Object { $_ })) { $gateways += $gw }
}
$ifIndexes = @($up | Microsoft.PowerShell.Core\ForEach-Object { $_.ifIndex })
$peers = @(NetTCPIP\Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object {
  $ifIndexes -contains $_.InterfaceIndex -and $_.State -in 'Reachable', 'Stale', 'Delay', 'Probe' -and
  $_.IPAddress -notmatch '^(224\.|239\.|255\.|169\.254\.)' -and $_.IPAddress -notlike '*.255' -and $gateways -notcontains $_.IPAddress
})
if ($peers.Count -gt 0) {
  say ('Local network peers currently seen on this subnet: ' + (($peers | Microsoft.PowerShell.Utility\Select-Object -First 8 | Microsoft.PowerShell.Core\ForEach-Object { $_.IPAddress }) -join ', '))
} else {
  say 'No other local PCs or NAS devices are currently in the neighbor table (normal if none were contacted yet, or if router AP/client isolation is on).'
}

# Inspect Windows 11 24H2 SMB client security settings and SMBClient Security/Connectivity logs without weakening security.
$smb = SmbShare\Get-SmbClientConfiguration -ErrorAction SilentlyContinue
if ($smb) {
  say ('SMB client policy: RequireSecuritySignature=' + $smb.RequireSecuritySignature + ', EnableInsecureGuestLogons=' + $smb.EnableInsecureGuestLogons)
}
$secEvents = @(recent 'Microsoft-Windows-SmbClient/Security' 'Microsoft-Windows-SMBClient' @(31017, 31010) 7 15)
$connEvents = @(recent 'Microsoft-Windows-SmbClient/Connectivity' 'Microsoft-Windows-SMBClient' @(31010, 30804, 30805, 30809) 7 15)
$window = period 7
$guestBlocks = @($secEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 31017 })
$smbFails = @($secEvents + $connEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -in 31010, 30804, 30805, 30809 })
if ($guestBlocks.Count -gt 0) {
  maybe ('Windows blocked ' + $guestBlocks.Count + ' insecure guest sign-ins to a shared folder or NAS ' + $window + ' (SMBClient event 31017). Windows 11 (version 24H2) blocks passwordless guest access by default: set a username and password on the NAS or update its firmware (TidyWindow never weakens file sharing security silently).')
} elseif ($smbFails.Count -gt 0) {
  $latest = $smbFails[0]
  $msg = ($latest.Message -split [char]10)[0].Trim()
  if ($smb -and $smb.RequireSecuritySignature) {
    maybe ('Windows could not connect to a shared folder or NAS ' + $window + ' (SMBClient event ' + $latest.Id + '). Windows 11 (version 24H2) requires SMB signing (signed file sharing) by default: turn on SMB 2/3 signing on the NAS or update its firmware, and use a named account. Detail: ' + $msg)
  } else {
    maybe ('File sharing (SMB) connection failure logged ' + $window + ' (SMBClient event ' + $latest.Id + '): ' + $msg)
  }
}

if ($script:wrong -eq 0) {
  good 'Network type, discovery services, firewall rules and file sharing logs look healthy.'
}
finish
