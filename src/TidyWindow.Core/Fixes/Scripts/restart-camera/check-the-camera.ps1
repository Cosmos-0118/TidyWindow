# Looks at whether Windows sees a camera that works, whether camera access is off for this whole PC, and the camera services.
#use services, camera, privacy
$found = @(cameras)
if ($found.Count -eq 0) {
  say 'Windows lists no camera.'
  if (@(brokenDevices | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'USB\VID_0000*' }).Count -gt 0) { maybe 'A USB device that Windows cannot identify is connected. It may be the camera.' }
  next 'If this PC has a camera: check the camera key, shutter or switch, switch it on in the BIOS, or plug the USB camera into another port.'
  finish
}
foreach ($device in $found) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 0) { good "$name reports no error." }
  elseif ($code -eq 22) { maybe "$name is switched off in Device Manager." 'device' }
  else { problem "$name has an error (code $code). $(deviceHint $code)" 'device' }
}
$server = service 'FrameServer'
if ($server -and $server.StartType -eq 'Disabled') { problem 'Windows Camera Frame Server is turned off, so apps cannot open the camera.' 'enable' }
$monitor = service 'FrameServerMonitor'
if ($monitor -and $monitor.StartType -eq 'Disabled') { maybe 'Windows Camera Frame Server Monitor is turned off.' 'enable' }
if ((consent 'HKLM:' 'webcam') -eq 'Deny' -or (forcedOff 'LetAppsAccessCamera')) {
  maybe 'Camera access is switched off for this whole PC.'
  next 'Switch it on under Settings > Privacy & security > Camera.'
}
next 'If only one app cannot use the camera, run Find out why the camera or microphone does not work.'
finish
