# Reads the privacy switches for the camera and microphone, which app uses them now or used them last, and whether Windows sees them.
#use services, camera, privacy
$started = [DateTime]::Now.AddSeconds(-[Diagnostics.Stopwatch]::GetTimestamp() / [Diagnostics.Stopwatch]::Frequency).ToFileTime()
foreach ($kind in @(@('webcam', 'camera', 'LetAppsAccessCamera'), @('microphone', 'microphone', 'LetAppsAccessMicrophone'))) {
  $id = $kind[0]; $word = $kind[1]
  $path = "Settings > Privacy & security > $($word.Substring(0,1).ToUpper() + $word.Substring(1))"
  $blocked = $true
  if (forcedOff $kind[2]) { maybe "A policy blocks every app from the $word."; next "On a work or school PC ask the administrator." }
  elseif ((consent 'HKLM:' $id) -eq 'Deny') { maybe "Access to the $word is switched off for this whole PC."; next "Switch it on under $path." }
  elseif ((consent 'HKCU:' $id) -eq 'Deny') { maybe "Access to the $word is switched off for your account."; next "Switch it on under $path." }
  elseif ((consent 'HKCU:' $id '\NonPackaged') -eq 'Deny') { maybe "Desktop apps (browsers, Zoom, Discord) may not use the $word."; next "Switch on 'Let desktop apps access your $word' under $path." }
  else { $blocked = $false; good "The privacy settings allow apps to use the $word." }
  $store = "HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\$id"
  $apps = @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $store -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.PSChildName -ne 'NonPackaged' }) + @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath "$store\NonPackaged" -ErrorAction SilentlyContinue)
  $last = $null; $using = @()
  foreach ($app in $apps) {
    $record = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $app.PSPath -ErrorAction SilentlyContinue
    $desktop = $app.PSChildName.Contains('#')
    $title = if ($desktop) { ($app.PSChildName -split '#')[-1] } else { ($app.PSChildName -split '_')[0] }
    if (-not $blocked -and $record.Value -eq 'Deny') { maybe "$title is not allowed to use the $word."; next "Allow it under $path." }
    if (-not $record.LastUsedTimeStart) { continue }
    # A stop time of 0 means in use. One left over from before the last restart, or from a program that is gone, does not count.
    if ($record.LastUsedTimeStop -eq 0 -and $record.LastUsedTimeStart -gt $started -and (-not $desktop -or (Microsoft.PowerShell.Management\Get-Process -Name ($title -replace '\.exe$', '') -ErrorAction SilentlyContinue))) { $using += $title }
    if (-not $last -or $record.LastUsedTimeStart -gt $last.Time) { $last = @{ Name = $title; Time = [long]$record.LastUsedTimeStart } }
  }
  if ($using.Count -gt 0) { maybe "The $word is in use right now by $(@($using | Microsoft.PowerShell.Utility\Select-Object -Unique) -join ', ')."; next "If another app cannot open the $word, close that one first." }
  elseif ($last) { say "Last app to use the ${word}: $($last.Name), on $([DateTime]::FromFileTime($last.Time).ToString('yyyy-MM-dd HH:mm'))." }
}
$found = @(cameras)
if ($found.Count -eq 0) { say 'Windows lists no camera.'; next 'If this PC has a camera: check the camera key or shutter, the BIOS, or the USB port.' }
foreach ($device in $found) {
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 0) { good "$(deviceName $device) reports no error." }
  elseif ($code -eq 22) { maybe "$(deviceName $device) is switched off in Device Manager."; next 'Run Restart the camera service with the option to turn the camera off and on.' }
  else { problem "$(deviceName $device) has an error (code $code). $(deviceHint $code)" }
}
$microphones = @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture' -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $_.PSPath -Name DeviceState -ErrorAction SilentlyContinue).DeviceState -eq 1 })
if ($microphones.Count -eq 0) { maybe 'No microphone is ready. None may be plugged in, or it is switched off.'; next 'Plug the microphone or headset in, or switch it on under Settings > System > Sound > All sound devices.' }
if ($found.Count -gt 0) { checkService 'FrameServer' }
checkService 'audiosrv'
finish
