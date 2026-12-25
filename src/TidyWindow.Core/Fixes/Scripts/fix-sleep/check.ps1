# Reads what keeps the PC awake, what woke it, which devices may wake it and whether it crashed while asleep, and says which of
# them matters. Listing what keeps it awake needs administrator rights. Nothing is changed.
#use say, events, wake
$power = "$env:SystemRoot\System32\powercfg.exe"
# A program's error text must not end the script: powercfg answers some questions only for an administrator.
$ErrorActionPreference = 'Continue'
$requests = @(& $power /requests 2>$null)
$told = $LASTEXITCODE -eq 0
$timers = @(); if ($told) { $timers = @(& $power /waketimers 2>$null) }
$ErrorActionPreference = 'Stop'
$section = ''
for ($i = 0; $told -and $i -lt $requests.Count; $i++) {
  $line = "$($requests[$i])".Trim()
  if ($line -cmatch '^([A-Z]+):$') { $section = $matches[1]; continue }
  if ($line -notmatch '^\[(PROCESS|DRIVER|SERVICE)\]\s*(.+)$') { continue }
  $kind = $matches[1]; $who = $matches[2]
  if ($who -match '\\([^\\]+\.exe)') { $who = $matches[1] }
  $why = ''; if ($i + 1 -lt $requests.Count) { $next = "$($requests[$i + 1])".Trim(); if ($next -and $next -notmatch '^\[|^[A-Z]+:$') { $why = ': ' + $next.TrimEnd('.') } }
  if ('SYSTEM', 'DISPLAY', 'AWAYMODE' -contains $section) {
    problem ($who + ' (' + $kind.ToLowerInvariant() + ') is keeping the PC awake right now' + $why + '.')
    if ($kind -eq 'PROCESS') { next ('Close ' + $who + ', or stop what it is playing or doing, and the PC can sleep.') }
    elseif ($kind -eq 'DRIVER') { next 'Stop any sound or video that is playing. If nothing is, update that device''s driver.' }
    else { next 'Let that Windows task finish. If it never does, restart Windows.' }
  } else { say ($who + ' asks for something that does not block sleep' + $why + '.') }
}
if ($told -and $script:wrong -eq 0) { good 'No program or driver is keeping the PC awake right now.' }
$timer = @($timers | Microsoft.PowerShell.Core\Where-Object { $_ -match '\[(PROCESS|SERVICE)\]' })
foreach ($line in @($timer | Microsoft.PowerShell.Utility\Select-Object -First 3)) { maybe ('A timer is set to wake the PC. ' + "$line".Trim()) }
if ($timer.Count -gt 0) { next 'To stop timed wakes, set Sleep > Allow wake timers to Disable in the advanced power settings.' }

# Every wake Windows logged, with what caused it.
$wakes = @(recent 'System' 'Microsoft-Windows-Power-Troubleshooter' @(1) 14 60)
$sources = @($wakes | Microsoft.PowerShell.Core\ForEach-Object { "$(eventValue $_ 'WakeSourceText')".Trim() } | Microsoft.PowerShell.Core\Where-Object { $_ })
if ($wakes.Count -gt 0) { say ('Woken ' + $wakes.Count + ' time(s) ' + (period 14) + ', most recently ' + $wakes[0].TimeCreated.ToString('g') + '.') }
foreach ($group in @($sources | Microsoft.PowerShell.Utility\Group-Object | Microsoft.PowerShell.Utility\Sort-Object Count -Descending | Microsoft.PowerShell.Utility\Select-Object -First 3)) { say ('  ' + $group.Count + ' time(s) by: ' + $group.Name) }
$armed = @(armedDevices)
if ($armed.Count -gt 0) { say ('Allowed to wake the PC: ' + ($armed -join ', ') + '.') } else { say 'No device is allowed to wake the PC.' }
if ($wakes.Count -ge 3) {
  if (@(armedOfClass 'Net').Count -gt 0) { maybe 'A network adapter may wake the PC, a common reason for waking by itself.' 'network' }
  if (@(armedOfClass 'Mouse').Count -gt 0) { maybe 'A mouse may wake the PC; a small bump is enough.' 'mouse' }
}
$slept = @(recent 'System' 'Microsoft-Windows-Kernel-Power' @(41) 14 20 | Microsoft.PowerShell.Core\Where-Object { [int]"0$(eventValue $_ 'SleepInProgress')" -gt 0 })
if ($slept.Count -gt 0) {
  problem ('The PC crashed or lost power ' + $slept.Count + ' time(s) while going to sleep or waking ' + (period 14) + '.')
  next 'Update the chipset, graphics and network drivers and the BIOS from the PC maker. Turning on Rebuild the hibernation file here can help when it happens with Fast Startup.'
}
say ''
$ErrorActionPreference = 'Continue'
& $power /availablesleepstates 2>$null | Microsoft.PowerShell.Core\ForEach-Object { say $_ }
exit $(if ($script:wrong) { 1 } else { 0 })
