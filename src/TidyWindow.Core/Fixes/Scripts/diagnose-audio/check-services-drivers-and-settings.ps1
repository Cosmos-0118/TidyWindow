# Reads what lies behind silent or wrong sound: the services, the drivers, add-ons, audio enhancements, crashes, microphone privacy and Fast Startup.
#use services, devices, events, privacy
foreach ($name in 'audiosrv', 'AudioEndpointBuilder') { checkService $name }
$scheduler = service 'MMCSS'
if ($scheduler -and $scheduler.StartType -eq 'Disabled') { maybe 'Multimedia Class Scheduler is turned off, which can make sound crackle.' }
foreach ($name in 'RtkAudioUniversalService', 'RtkAudUService', 'WavesSysSvc', 'WavesAudioService', 'NahimicService', 'DolbyDAXAPI', 'DTSApo4Service', 'CxAudioSvc', 'CxUtilSvc') {
  $addOn = service $name
  if (-not $addOn) { continue }
  if ($addOn.StartType -eq 'Disabled') { maybe ($addOn.DisplayName + ' is turned off. On some PCs plugged in headphones then go unnoticed.') }
  elseif ($addOn.StartType -eq 'Automatic' -and $addOn.Status -ne 'Running') { maybe ($addOn.DisplayName + ' should be running but is stopped.') }
  else { say ($addOn.DisplayName + ': ' + $addOn.Status) }
}
$hardware = @(PnpDevice\Get-PnpDevice -Class MEDIA -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { -not (virtualDevice $_) })
if ($hardware.Count -eq 0) { say 'Windows lists no sound hardware.'; next 'If this PC should have sound, check that the sound chip is switched on in the BIOS and install the sound driver from the PC maker.' }
foreach ($device in $hardware) {
  $name = deviceName $device
  $data = @{}
  foreach ($p in @(PnpDevice\Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName 'DEVPKEY_Device_DriverProvider', 'DEVPKEY_Device_DriverVersion', 'DEVPKEY_Device_DriverDate' -ErrorAction SilentlyContinue)) { $data[$p.KeyName] = $p.Data }
  $date = $data['DEVPKEY_Device_DriverDate']
  say "$name, driver $($data['DEVPKEY_Device_DriverProvider']) $($data['DEVPKEY_Device_DriverVersion'])$(if ($date -is [DateTime]) { ' of ' + $date.ToString('yyyy-MM-dd') })"
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 22) { maybe "$name is switched off in Device Manager." }
  elseif ($code -ne 0) { problem "$name has a driver error (code $code). $(deviceHint $code)" }
  elseif ($data['DEVPKEY_Device_DriverProvider'] -eq 'Microsoft' -and $name -like '*High Definition Audio Device*') { maybe "$name uses the general Windows driver, which often misses the headphone jack."; next 'Install the sound driver from the PC or motherboard maker.' }
}
$enhanced = @()
$render = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render'
foreach ($key in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $render -ErrorAction SilentlyContinue)) {
  if ([int](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $key.PSPath -Name DeviceState -ErrorAction SilentlyContinue).DeviceState -ne 1) { continue }
  $info = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($key.PSPath + '\Properties') -ErrorAction SilentlyContinue
  $effects = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($key.PSPath + '\FxProperties') -ErrorAction SilentlyContinue
  if ($effects -and $effects.'{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5' -ne 1) { $enhanced += "$($info.'{a45c254e-df1c-4efd-8020-67d146a850e0},2')" }
}
foreach ($effect in @(PnpDevice\Get-PnpDevice -Class AudioProcessingObject -PresentOnly -ErrorAction SilentlyContinue)) { say ('Effects component: ' + $effect.FriendlyName) }
if ($enhanced.Count -gt 0) { say ('Audio enhancements are not switched off for: ' + ($enhanced -join ', ') + '.') }
$crashes = @(programCrashes 'audiodg.exe') + @(serviceStops 'audiosrv', 'AudioEndpointBuilder')
if ($crashes.Count -gt 0) {
  $part = @($crashes | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 1000 } | Microsoft.PowerShell.Core\ForEach-Object { $_.Properties[3].Value }) | Microsoft.PowerShell.Utility\Select-Object -First 1
  problem ("The sound system crashed $($crashes.Count) time(s) $(period 7)" + $(if ($part) { ", last in $part" } else { '' }) + '. An audio effect or driver is the usual cause.')
  next 'Turn off Audio enhancements (Settings > System > Sound > the device > Audio enhancements > Off), then update the sound driver from the PC maker.'
} elseif ($enhanced.Count -gt 0) { say 'If sound is silent, crackles or sounds wrong: Settings > System > Sound > the device > Audio enhancements > Off.' }
if ((consent 'HKLM:' 'microphone') -eq 'Deny' -or (consent 'HKCU:' 'microphone') -eq 'Deny' -or (forcedOff 'LetAppsAccessMicrophone')) {
  maybe 'Microphone access is switched off, so no app can hear a microphone or headset.'
  next 'To use a microphone, switch it on under Settings > Privacy & security > Microphone.'
}
$hours = fastStartupHours
if ($hours -gt 24) { maybe "Windows has not fully restarted for $hours hours, because Fast Startup is on. A stuck sound driver stays stuck."; next 'Use Restart, or shut down while holding Shift, then plug the headphones in again.' }
if ($script:wrong -gt 0) { next 'Run Restart sound services first. If a jack or USB headset is still not noticed, tick its option to restart the sound hardware.' }
finish
