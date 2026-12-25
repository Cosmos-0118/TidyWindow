# Checks Windows VPN services (RasMan, IKEEXT, PolicyAgent, SstpSvc, BFE), WAN Miniport adapters, configured Windows VPN profiles,
# the L2TP behind NAT registry value (reported only), and recent RasClient failure events with plain-English error code explanations. Nothing is changed.
#use services, devices, events

$miniports = @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'SWD\MSRRAS\*' -or $_.FriendlyName -like '*WAN Miniport*' })
if ($miniports.Count -eq 0) {
  say 'No WAN Miniport network adapters were found in Device Manager.'
} else {
  $badMini = 0
  foreach ($m in $miniports) {
    $code = [int]$m.ConfigManagerErrorCode
    $label = deviceName $m
    if ($code -eq 22) {
      $badMini++
      problem ($label + ' is turned off in Device Manager.')
    } elseif ($code -ne 0) {
      $badMini++
      problem ($label + ' reports an error (code ' + $code + '): ' + $m.ProblemDescription)
      next (deviceHint $code)
    }
  }
  if ($badMini -eq 0) { good ('All ' + $miniports.Count + ' VPN network adapters (WAN Miniport) are healthy.') }
}

# Read configured built-in Windows VPN profiles (user and machine) without changing anything.
$profiles = @()
try { $profiles += @(VpnClient\Get-VpnConnection -ErrorAction SilentlyContinue) } catch { }
try { $profiles += @(VpnClient\Get-VpnConnection -AllUserConnection -ErrorAction SilentlyContinue) } catch { }
if ($profiles.Count -gt 0) {
  foreach ($vp in $profiles) {
    say ('VPN profile ' + $vp.Name + ': type ' + $vp.TunnelType + ', status ' + $vp.ConnectionStatus)
  }
} else {
  say 'No built-in Windows VPN profile is set up (third-party VPN apps manage their own connections).'
}

# Windows starts these when a VPN connects, so a stopped one is normal. A turned off one only matters to someone who has a VPN set up.
foreach ($name in 'IKEEXT', 'RasMan', 'PolicyAgent', 'SstpSvc') {
  $s = service $name
  if (-not $s) { continue }
  if ($s.StartType -ne 'Disabled') { say ($s.DisplayName + ': ' + $s.Status) }
  elseif ($profiles.Count -gt 0) { problem ($s.DisplayName + ' is turned off, so a Windows VPN cannot connect.') 'enable' }
  else { say ($s.DisplayName + ' is turned off. A Windows VPN would need it.') }
}
checkService 'BFE'

# Report L2TP/IPsec behind NAT registry setting only; never modify it automatically.
$natVal = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\PolicyAgent' -Name AssumeUDPEncapsulationContextOnSendRule -ErrorAction SilentlyContinue).AssumeUDPEncapsulationContextOnSendRule
$natText = switch ($natVal) {
  1 { '1 (allows L2TP/IPsec when the VPN server is behind NAT)' }
  2 { '2 (allows L2TP/IPsec when both this PC and the VPN server are behind NAT)' }
  0 { '0 (Windows blocks L2TP/IPsec behind NAT)' }
  default { 'not set (Windows default: blocks L2TP/IPsec behind NAT)' }
}
say ('L2TP behind NAT setting (AssumeUDPEncapsulationContextOnSendRule): ' + $natText)

function vpnErrorText([int]$code) {
  switch ($code) {
    809 { 'The VPN server did not respond. Usually UDP ports 500 and 4500 are blocked, or L2TP behind a home router requires AssumeUDPEncapsulationContextOnSendRule set to 2.' }
    789 { 'L2TP security negotiation failed. Check the pre-shared key or certificate, and for L2TP behind a router check AssumeUDPEncapsulationContextOnSendRule.' }
    800 { 'The VPN tunnel could not be created. The VPN server is unreachable, blocked by a firewall, or the wrong VPN tunnel type is chosen.' }
    868 { 'The VPN server address could not be looked up (DNS failure). Check the server name or run Fix DNS and websites not loading.' }
    691 { 'Sign-in was denied: the username or password is wrong, or the server rejected the authentication method.' }
    720 { 'Windows could not agree on a network protocol (often a damaged or disabled WAN Miniport adapter).' }
    619 { 'The connection to the VPN server closed before finishing (often a router firewall or PPTP/GRE block).' }
    788 { 'L2TP security parameters did not match the server.' }
    812 { 'The VPN server policy refused this connection. Check with your VPN administrator.' }
    628 { 'The remote VPN server closed the connection before sign-in finished.' }
    734 { 'The PPP link control protocol was terminated by the VPN server.' }
    807 { 'The connection between this PC and the VPN server was interrupted by the network.' }
    13801 { 'IKEv2 certificate check failed: the server certificate is untrusted or expired, or this PC clock is wrong.' }
    default { 'Windows RasClient reported VPN error code ' + $code + '.' }
  }
}

# Read recent RasClient Application events (20225 connected, 20227 failed); recent uses since, so verification checks only events since the repair started.
$rasEvents = @(recent 'Application' 'RasClient' @(20225, 20227) 7 25)
$window = period 7
$lastOk = ($rasEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 20225 } | Microsoft.PowerShell.Utility\Select-Object -First 1)
$fails = @($rasEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 20227 })
if ($fails.Count -gt 0) {
  $latest = $fails[0]
  if (-not $lastOk -or $latest.TimeCreated -gt $lastOk.TimeCreated) {
    $dataItems = @(([xml]$latest.ToXml()).Event.EventData.Data)
    $profileName = if ($dataItems.Count -ge 2) { [string]$dataItems[1] } else { '' }
    $errCode = 0
    if ($dataItems.Count -ge 3) { [void][int]::TryParse([string]$dataItems[2], [ref]$errCode) }
    if ($errCode -eq 0 -and $latest.Message -match '\b(619|628|691|720|734|788|789|800|807|809|812|868|13801)\b') { $errCode = [int]$Matches[1] }
    $who = if ($profileName) { ' for ' + $profileName } else { '' }
    if ($errCode -gt 0) {
      maybe ('VPN failure ' + $window + $who + ' (error code ' + $errCode + '): ' + (vpnErrorText $errCode))
      if ($errCode -in 809, 789 -and $natVal -ne 2) {
        next 'For an L2TP/IPsec VPN behind a router, follow the Microsoft Learn guide to set PolicyAgent\AssumeUDPEncapsulationContextOnSendRule (a number value) to 2, then restart Windows. Also check that UDP ports 500 and 4500 are open.'
      } elseif ($errCode -eq 868) {
        next 'Check the VPN server address, or run Fix DNS and websites not loading.'
      } elseif ($errCode -eq 691) {
        next 'Re-enter your VPN username and password, and check the allowed sign-in method.'
      } elseif ($errCode -eq 13801) {
        next 'Run Fix the clock, and check that the VPN server security certificate is trusted.'
      }
    } else {
      maybe ('VPN failure logged ' + $window + $who + ' (VPN connection log event 20227).')
    }
  }
}

if ($script:wrong -eq 0) {
  good 'VPN services and VPN network adapters (WAN Miniport) look healthy.'
}
finish
