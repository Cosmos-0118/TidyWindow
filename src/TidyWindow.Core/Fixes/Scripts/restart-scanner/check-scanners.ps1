# Looks for the scanners, cameras and phones Windows can import from, whether they report an error, and the services behind scanning.
#use services, device-report, camera, events
$webcams = @(cameras | Microsoft.PowerShell.Core\ForEach-Object { $_.InstanceId })
# Drives are listed as portable devices too (SWD\WPDBUSENUM); they are not what a scan or photo import needs.
$found = @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { ($_.Class -eq 'Image' -or $_.Class -eq 'WPD') -and $_.InstanceId -notlike 'SWD\WPDBUSENUM\*' -and $_.InstanceId -notlike 'ROOT\*' -and $webcams -notcontains $_.InstanceId })
foreach ($device in $found) {
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 0) { good "$(deviceName $device) reports no error." }
  elseif ($code -eq 22) { maybe "$(deviceName $device) is switched off in Device Manager." }
  else { reportDevice $device }
}
$imaging = service 'stisvc'
if (-not $imaging) { say 'This PC does not have Windows Image Acquisition.' }
elseif ($imaging.StartType -eq 'Disabled') {
  if ($found.Count -gt 0) { problem 'Windows Image Acquisition is turned off, so apps cannot scan or import.' 'enable' }
  else { maybe 'Windows Image Acquisition is turned off, so apps could not scan or import.' 'enable' }
}
$detection = service 'ShellHWDetection'
if ($detection -and $detection.StartType -eq 'Disabled') { maybe 'Shell Hardware Detection is turned off, so Windows does not offer to import when something is plugged in.' 'enable' }
$stops = @(serviceStops 'stisvc')
if ($stops.Count -gt 0) { past "Windows Image Acquisition stopped by itself $($stops.Count) time(s) $(period 7). A scanner driver is the usual cause: install the newest one from the scanner maker." }
if ($found.Count -eq 0) {
  say 'Windows sees no scanner, camera or phone to import from.'
  next 'Switch the scanner on and check its cable. A network scanner is added under Settings > Bluetooth & devices > Printers & scanners. Unlock a phone and choose File transfer on it.'
}
finish
