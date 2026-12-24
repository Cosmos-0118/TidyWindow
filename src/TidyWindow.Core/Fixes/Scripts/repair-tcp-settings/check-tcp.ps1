# Compares Windows TCP auto-tuning, window scaling heuristics and Receive-Side Scaling against Windows defaults using
# numeric and enumerated properties, and flags leftover throttling or gaming registry tweaks. Nothing is changed.
#use net

$tcp = NetTCPIP\Get-NetTCPSetting -SettingName Internet -ErrorAction SilentlyContinue
if (-not $tcp) { $tcp = NetTCPIP\Get-NetTCPSetting -SettingName InternetCustom -ErrorAction SilentlyContinue }
if ($tcp) {
  $autoVal = [int]$tcp.AutoTuningLevelLocal
  $heurVal = [int]$tcp.ScalingHeuristics
  say ('Receive Window Auto-Tuning: ' + $tcp.AutoTuningLevelLocal + ' (' + $autoVal + ')')
  say ('TCP window scaling heuristics: ' + $tcp.ScalingHeuristics + ' (' + $heurVal + ')')
  if ($autoVal -ne 3) {
    problem ('Receive Window Auto-Tuning is set to ' + $tcp.AutoTuningLevelLocal + ' instead of Normal, which limits download speed.')
  }
  if ($heurVal -ne 0) {
    problem 'The TCP setting called window scaling heuristics is on, which can slow downloads.'
  }
} else { say 'Could not read Get-NetTCPSetting for the Internet template.' }

$off = NetTCPIP\Get-NetOffloadGlobalSetting -ErrorAction SilentlyContinue
if ($off) {
  $rssVal = [int]$off.ReceiveSideScaling
  say ('Receive-Side Scaling (RSS): ' + $off.ReceiveSideScaling + ' (' + $rssVal + ')')
  if ($rssVal -ne 1) {
    problem 'Receive-Side Scaling (RSS, which spreads network work across processor cores) is turned off, which limits network speed.'
  }
}

# Flag common gaming/optimizer registry leftovers as maybe without changing them silently.
$mm = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile' -Name NetworkThrottlingIndex -ErrorAction SilentlyContinue
if ($mm -and $null -ne $mm.NetworkThrottlingIndex -and [uint32]$mm.NetworkThrottlingIndex -ne 10) {
  $hex = '0x{0:X}' -f ([uint32]$mm.NetworkThrottlingIndex)
  maybe ('A gaming or network tweak changed a Windows traffic limit (NetworkThrottlingIndex is ' + $hex + ', normally 0xA).')
  $tweaked = $true
}
foreach ($adapter in @(adapters)) {
  $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\' + $adapter.InterfaceGuid
  $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
  if (-not $p) { continue }
  $found = @()
  if ($null -ne $p.TcpAckFrequency) { $found += 'TcpAckFrequency=' + $p.TcpAckFrequency }
  if ($null -ne $p.TCPNoDelay) { $found += 'TCPNoDelay=' + $p.TCPNoDelay }
  if ($found.Count -gt 0) {
    maybe ($adapter.Name + ' has leftover values from a network optimizer (' + ($found -join ', ') + ').')
    $tweaked = $true
  }
}

if ($tweaked) { next 'If your internet is fine, leave it. If not, undo it in the tool that made the change.' }

if ($script:wrong -eq 0) {
  good 'Receive Window Auto-Tuning, window scaling heuristics and Receive-Side Scaling are all at Windows defaults.'
}
finish
