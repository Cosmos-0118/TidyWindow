# Reads how long the last starts of Windows took and which drivers, services and programs Windows itself recorded as slowing them
# down. Needs administrator rights. Nothing is changed.
#use say, events
$log = 'Microsoft-Windows-Diagnostics-Performance/Operational'
try { $null = Microsoft.PowerShell.Diagnostics\Get-WinEvent -ListLog $log -ErrorAction Stop }
catch { say 'Windows only lets an administrator read its startup measurements.'; exit 2 }
$boots = @(recent $log 'Microsoft-Windows-Diagnostics-Performance' @(100) 90 5)
if ($boots.Count -eq 0) { say ('Windows has not measured a start ' + (period 90) + ', so there is nothing to compare.') }
$total = 0; $main = 0
foreach ($boot in $boots) {
  $t = [long]"0$(eventValue $boot 'BootTime')"; $m = [long]"0$(eventValue $boot 'MainPathBootTime')"
  $total += $t; $main += $m
  say ('Start of ' + $boot.TimeCreated.ToString('g') + ': ' + [Math]::Round($t / 1000) + ' s in all, ' + [Math]::Round($m / 1000) + ' s until the desktop, ' + [Math]::Round(($t - $m) / 1000) + ' s more until it settled.')
}
$slow = $false
if ($boots.Count -gt 0) {
  $total = [Math]::Round($total / $boots.Count / 1000); $main = [Math]::Round($main / $boots.Count / 1000)
  $slow = $main -gt 60 -or $total -gt 120
  if ($slow) { problem ('Windows takes about ' + $main + ' seconds to reach the desktop and ' + $total + ' seconds to settle.') }
  else { good ('Windows reaches the desktop in about ' + $main + ' seconds and settles after ' + $total + '.') }
}
$firmware = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power' -ErrorAction SilentlyContinue).FwPOSTTime
if ($firmware -gt 30000) { maybe ('The motherboard firmware takes ' + [Math]::Round($firmware / 1000) + ' seconds before Windows even begins.'); next 'Update the BIOS from the PC maker, and turn on its fast boot setting.' }
$system = @(Storage\Get-Partition -DriveLetter $env:SystemDrive.Substring(0, 1) -ErrorAction SilentlyContinue | Storage\Get-Disk -ErrorAction SilentlyContinue)
if ($system.Count -gt 0) {
  $disk = @(Storage\Get-PhysicalDisk -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { "$($_.DeviceId)" -eq "$($system[0].Number)" })
  if ($disk.Count -gt 0 -and "$($disk[0].MediaType)" -eq 'HDD') { problem 'Windows is installed on a hard disk, which is the main thing that makes a start slow.'; next 'Moving Windows to an SSD makes the biggest difference. Check the drive for errors can tell whether the disk is also failing.' }
}
# 101 programs, 102 drivers, 103 services, 109 devices; each carries how much longer than usual it took.
$culprits = @{}
foreach ($entry in @(recent $log 'Microsoft-Windows-Diagnostics-Performance' @(101, 102, 103, 109) 90 300)) {
  $name = "$(eventValue $entry 'Name')"
  if (-not $name) { continue }
  if (-not $culprits[$name]) { $culprits[$name] = [pscustomobject]@{ Name = $name; Shown = "$(eventValue $entry 'FriendlyName')"; Kind = $entry.Id; Path = "$(eventValue $entry 'Path')"; Count = 0; Extra = [long]0 } }
  $culprits[$name].Count++
  $culprits[$name].Extra += [long]"0$(eventValue $entry 'DegradationTime')"
}
$worst = @($culprits.Values | Microsoft.PowerShell.Utility\Sort-Object Extra -Descending | Microsoft.PowerShell.Utility\Select-Object -First 5)
# One piece of advice for each kind of cause, naming everything it is about, not the same sentence once for each.
$apps = @(); $drivers = @(); $services = @(); $devices = @()
foreach ($item in $worst) {
  $label = $item.Shown; if (-not $label) { $label = $item.Name }
  $what = @{ 101 = 'program'; 102 = 'driver'; 103 = 'service'; 109 = 'device' }[[int]$item.Kind]
  $seconds = [Math]::Round($item.Extra / $item.Count / 1000, 1)
  # One slow start is chance; something recorded again and again is a cause.
  if ($seconds -lt 2) { continue }
  $text = 'The ' + $what + ' ' + $label + ' delayed ' + $item.Count + ' start(s), by about ' + $seconds + ' s each.'
  if ($slow -and $item.Count -ge 2) { problem $text } else { maybe $text }
  # Parts of Windows, its antivirus and the web view other apps draw with are not startup apps a person can turn off.
  $own = $item.Path -like '*\Windows\*' -or $item.Path -like '*\Windows Defender\*' -or $item.Path -like '*\EdgeWebView\*'
  switch ([int]$item.Kind) {
    101 { if (-not $own) { $apps += $label } }
    102 { $drivers += $label }
    103 { if (-not $own) { $services += $label } }
    109 { $devices += $label }
  }
}
if ($apps.Count -gt 0) { next ('In Task Manager > Startup apps, turn off any of these you do not need right after start: ' + ($apps -join ', ') + '.') }
if ($drivers.Count -gt 0) { next ('Get newer drivers from the PC or device maker for: ' + ($drivers -join ', ') + '.') }
if ($services.Count -gt 0) { next ('Update these, or remove the program that installed them if you no longer use it: ' + ($services -join ', ') + '.') }
if ($devices.Count -gt 0) { next ('Update the driver, or unplug the device if you do not need it at start: ' + ($devices -join ', ') + '.') }
if ($worst.Count -eq 0 -and $boots.Count -gt 0) { say 'Windows recorded no driver, service or program as slowing the start.' }
finish
