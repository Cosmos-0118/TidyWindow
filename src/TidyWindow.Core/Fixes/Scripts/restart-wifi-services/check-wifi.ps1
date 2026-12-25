# Checks Wi-Fi hardware, Airplane Mode, WLAN/NLA services, adapter status, driver errors and age, recent WLAN disconnect
# and roaming events with reason codes, and NCSI active probe policies that cause a false "no internet" icon. Nothing is changed.
#use net-diag, services, devices, events

$wifi = @(wifiAdapters)
$wifiPnp = @(PnpDevice\Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -match '^(PCI|USB|SD|ACPI)\\' -and $_.FriendlyName -match 'Wi-Fi|Wireless|WLAN|802\.11' })
$hasWifi = ($wifi.Count -gt 0 -or $wifiPnp.Count -gt 0)

# When verifying after restarting Wi-Fi services or the adapter, give Windows up to 25 seconds to reconnect and update NCSI.
if ((verifying) -and $hasWifi -and -not (airplaneMode)) {
  $limit = [DateTime]::UtcNow.AddSeconds(25)
  do {
    $onlineNow = @(NetConnection\Get-NetConnectionProfile -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.IPv4Connectivity -eq 'Internet' -or $_.IPv6Connectivity -eq 'Internet' })
    if ($onlineNow.Count -gt 0) { break }
    Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2
  } while ([DateTime]::UtcNow -lt $limit)
}

# Check NCSI active probing policy and false "no internet" icon (applies to both Wi-Fi and Ethernet PCs).
$ncsiPol = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\NetworkConnectivityStatusIndicator' -Name NoActiveProbe -ErrorAction SilentlyContinue
if ($ncsiPol -and $ncsiPol.NoActiveProbe -eq 1) {
  maybe 'A policy stops Windows from checking the internet, so the network icon can say "no internet" while everything works. Privacy tools often set it.'
  next 'Remove NoActiveProbe under HKLM\SOFTWARE\Policies\Microsoft\Windows\NetworkConnectivityStatusIndicator (or Group Policy), then restart.'
}
$nlaProbe = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet' -Name EnableActiveProbing -ErrorAction SilentlyContinue
if ($nlaProbe -and $null -ne $nlaProbe.EnableActiveProbing -and $nlaProbe.EnableActiveProbing -eq 0) {
  maybe 'The internet check of Windows is turned off, so the network icon can say "no internet" while everything works. Privacy tools do that.'
  next 'Set EnableActiveProbing back to 1 under HKLM\SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet, then restart.'
}

$profiles = @(NetConnection\Get-NetConnectionProfile -ErrorAction SilentlyContinue)
$online = @($profiles | Microsoft.PowerShell.Core\Where-Object { $_.IPv4Connectivity -eq 'Internet' -or $_.IPv6Connectivity -eq 'Internet' })
foreach ($p in $profiles) { say ($p.Name + ' (' + $p.InterfaceAlias + '): IPv4 ' + $p.IPv4Connectivity + ', IPv6 ' + $p.IPv6Connectivity) }
if ($profiles.Count -gt 0 -and $online.Count -eq 0) {
  if (internetAnswers) {
    problem 'Windows reports "no internet", even though the internet actually works. Restarting the network services usually clears this.'
  } elseif (-not $hasWifi) {
    say 'No internet connection is reported on the active network.'
  }
}

if (-not $hasWifi) {
  say 'No Wi-Fi hardware was found on this PC.'
  if ($script:wrong -eq 0) { good 'The Windows internet check (NCSI) looks healthy.' }
  finish
}

if (airplaneMode) {
  blocked 'Airplane Mode is on, which switches Wi-Fi off.'
  next 'Turn Airplane Mode off in Settings > Network & internet > Airplane mode (or with the airplane key on the keyboard).'
} else { say 'Airplane Mode is off.' }

foreach ($name in 'WlanSvc', 'Wcmsvc', 'NlaSvc') {
  $s = service $name
  if (-not $s) { continue }
  if ($s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') 'enable' }
  elseif ($s.Status -eq 'Running') { say ($s.DisplayName + ' is running.') }
  elseif ($s.StartType -eq 'Automatic') { problem ($s.DisplayName + ' should be running but is stopped.') }
  else { say ($s.DisplayName + ' is stopped (starts on demand).') }
}

foreach ($w in $wifi) {
  say ($w.Name + ' (' + $w.InterfaceDescription + '): ' + $w.Status + ', ' + $w.LinkSpeed)
  if ($w.Status -eq 'Disabled') { blocked ($w.Name + ' is turned off.') 'adapter' }
}
foreach ($dev in $wifiPnp) {
  $name = deviceName $dev
  $code = [int]$dev.ConfigManagerErrorCode
  if ($code -eq 22) { blocked ($name + ' is turned off in Device Manager.') 'adapter' }
  elseif ($code -ne 0) {
    problem ($name + ' reports a driver or hardware problem (code ' + $code + '): ' + $dev.ProblemDescription)
    next (deviceHint $code)
  }
  $drvDate = (PnpDevice\Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName 'DEVPKEY_Device_DriverDate' -ErrorAction SilentlyContinue).Data
  $drvInfo = deviceDriver $dev.InstanceId
  if ($drvDate -is [DateTime]) {
    say ('Wi-Fi driver: ' + $drvInfo + ', dated ' + $drvDate.ToString('yyyy-MM-dd'))
    if (([DateTime]::Now - $drvDate).TotalDays -gt 1095) {
      maybe ('The Wi-Fi driver for ' + $name + ' is from ' + $drvDate.ToString('yyyy-MM-dd') + ' (over 3 years old). Updating it from the PC or chip maker often fixes dropouts.')
    }
  }
}

$wifiUp = @($wifi | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Up' })
$wiredUp = @(adapters 'Up' | Microsoft.PowerShell.Core\Where-Object { $_.PhysicalMediaType -notlike '*802.11*' -and $_.InterfaceDescription -notmatch 'Wi-Fi|Wireless|WLAN|802\.11' })
if ($wifiUp.Count -gt 0) {
  $sig = wifiSignal
  if ($sig) {
    say ('Wi-Fi signal' + $(if ($sig.Ssid) { ' (' + $sig.Ssid + ')' } else { '' }) + ': ' + $sig.Bars + ' of 5 bars')
    if ($sig.Bars -le 1) { maybe ('Wi-Fi signal is very weak (' + $sig.Bars + ' of 5 bars), which causes disconnects.') }
  }
} elseif (-not (airplaneMode) -and @($wifi | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'Disabled' }).Count -eq 0) {
  if ($wiredUp.Count -gt 0) { say 'Wi-Fi is not connected, but Ethernet is connected.' }
  else { blocked 'Wi-Fi is not connected to a network.' }
}

# Inspect recent WLAN-AutoConfig operational events (recent already uses since, so verification counts only events since the repair started).
$wlanEvents = @(recent 'Microsoft-Windows-WLAN-AutoConfig/Operational' 'Microsoft-Windows-WLAN-AutoConfig' @(8001, 8002, 8003, 11001, 11002, 11006, 11011) 2 50)
$window = period 2
$lastOk = ($wlanEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 8001 } | Microsoft.PowerShell.Utility\Select-Object -First 1)
$fails = @($wlanEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -in 8002, 11002, 11006, 11011 })
$discs = @($wlanEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 8003 })
$assocs = @($wlanEvents | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 11001 })

if ($fails.Count -gt 0) {
  $latest = $fails[0]
  $ssid = eventValue $latest 'SSID'
  $code = eventValue $latest 'ReasonCode'
  $why = eventValue $latest 'FailureReason'; if (-not $why) { $why = eventValue $latest 'ReasonText' }
  $detail = 'event ' + $latest.Id + $(if ($ssid) { ' on ' + $ssid } else { '' }) + $(if ($code) { ', reason code ' + $code } else { '' }) + $(if ($why) { ' (' + $why + ')' } else { '' })
  $recovered = $wifiUp.Count -gt 0 -and $lastOk -and $lastOk.TimeCreated -gt $latest.TimeCreated
  if ($fails.Count -ge 3 -and -not $recovered) {
    problem ('Wi-Fi failed to connect ' + $fails.Count + ' times ' + $window + ': most recent ' + $detail + '.')
  } else {
    maybe ('Wi-Fi connection failure ' + $window + ' (' + $detail + ').')
  }
}
if ($discs.Count -ge 4) {
  $latestD = $discs[0]
  $dReason = eventValue $latestD 'Reason'
  $dCode = eventValue $latestD 'ReasonCode'
  maybe ('Wi-Fi disconnected ' + $discs.Count + ' times ' + $window + ' (event 8003, code ' + $dCode + $(if ($dReason) { ': ' + $dReason } else { '' }) + '). Turning off Wi-Fi power saving often helps.') 'power'
} elseif ($assocs.Count -ge 10) {
  maybe ('Wi-Fi reconnected or switched access points ' + $assocs.Count + ' times ' + $window + ' (event 11001), which can feel like brief drops.') 'power'
}

if ($script:wrong -eq 0) {
  good 'Wi-Fi hardware, services and the Windows internet check all look healthy.'
}
finish
