# Looks at the sound services, the sound hardware, what Windows can play through, and whether parts of the sound system keep crashing.
#use services, devices, events
foreach ($name in 'audiosrv', 'AudioEndpointBuilder') { checkService $name 'enable' }
$scheduler = service 'MMCSS'
if ($scheduler -and $scheduler.StartType -eq 'Disabled') { maybe 'Multimedia Class Scheduler is turned off, which can make sound crackle.' 'enable' }
# The Realtek, Waves and Conexant add-ons also sense the headphone jack, so a stopped one that should run is a fault. The others only add effects.
foreach ($name in 'RtkAudioUniversalService', 'RtkAudUService', 'WavesSysSvc', 'WavesAudioService', 'NahimicService', 'DolbyDAXAPI', 'DTSApo4Service', 'CxAudioSvc', 'CxUtilSvc') {
  $addOn = service $name
  if (-not $addOn) { continue }
  if ($addOn.StartType -eq 'Disabled') { maybe ($addOn.DisplayName + ' is turned off. On some PCs plugged in headphones then go unnoticed.') }
  elseif ($addOn.Status -ne 'Running' -and $addOn.StartType -eq 'Automatic') {
    if ($name -like 'Rtk*' -or $name -like 'Waves*' -or $name -like 'Cx*') { problem ($addOn.DisplayName + ' should be running but is stopped. It senses the headphone jack.') }
    else { maybe ($addOn.DisplayName + ' is stopped.') }
  }
}
$real = '^(HDAUDIO|INTELAUDIO|USB|PCI|ACPI|SOUNDWIRE)\\'
$hardware = @(PnpDevice\Get-PnpDevice -Class MEDIA -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -match $real })
# A sound chip with no driver is not listed with the sound devices at all.
$unclaimed = @(brokenDevices | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -match '^(HDAUDIO|INTELAUDIO|SOUNDWIRE)\\' -and $_.Class -ne 'MEDIA' })
foreach ($device in $hardware + $unclaimed) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 22) { maybe "$name is switched off in Device Manager." 'enable-endpoints' }
  elseif ($code -ne 0) { problem "$name has a driver error (code $code). $(deviceHint $code)" }
  else { say "${name}: Windows reports no error." }
}
$ready = @(); $unplugged = @(); $off = @()
$root = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render'
foreach ($key in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
  $state = [int](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $key.PSPath -Name DeviceState -ErrorAction SilentlyContinue).DeviceState
  if ($state -band 4) { continue }
  $info = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($key.PSPath + '\Properties') -ErrorAction SilentlyContinue
  $label = "$($info.'{a45c254e-df1c-4efd-8020-67d146a850e0},2') ($($info.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6'))"
  if ($state -band 0x10000000) { $off += $label }
  elseif ($state -band 8) { $unplugged += $label }
  elseif (($state -band 1) -and $label -notmatch 'virtual|cable|voicemeeter') { $ready += $label }
}
if ($off.Count -gt 0) { maybe ('Switched off in Sound settings: ' + ($off -join ', ') + '.') }
if ($ready.Count -gt 0) { good ('Windows can play sound through: ' + ($ready -join ', ') + '.') }
elseif ($hardware.Count -eq 0 -and $unclaimed.Count -eq 0) {
  say 'Windows lists no sound hardware.'
  next 'If this PC should have sound, check that the sound chip is switched on in the BIOS and install the sound driver from the PC or motherboard maker.'
} else {
  # With a healthy sound chip this may only mean that nothing is plugged in, which is no fault; the repair still goes on to restart the hardware.
  if ($script:wrong -eq 0 -and $unplugged.Count -gt 0) { blocked 'No speakers or headphones are ready to play sound. If some are plugged in, Windows does not notice them.' 'devices' }
  else { problem 'No speakers or headphones are ready to play sound.' 'devices' }
  if ($unplugged.Count -gt 0) { next ('Windows sees nothing plugged into: ' + ($unplugged -join ', ') + '. Push the plug all the way in, try another port, then shut down while holding Shift and switch on again.') }
  if ($off.Count -gt 0) { next 'Switch the device on again under Settings > System > Sound > All sound devices > the device > Allow.' }
  next 'Run Diagnose sound and wired headphones for the drivers and settings behind this.'
}
$crashes = @(programCrashes 'audiodg.exe') + @(serviceStops 'audiosrv', 'AudioEndpointBuilder')
if ($crashes.Count -gt 0) {
  $part = @($crashes | Microsoft.PowerShell.Core\Where-Object { $_.Id -eq 1000 } | Microsoft.PowerShell.Core\ForEach-Object { $_.Properties[3].Value }) | Microsoft.PowerShell.Utility\Select-Object -First 1
  $text = "The sound system crashed $($crashes.Count) time(s) $(period 7)" + $(if ($part) { ", last in $part" } else { '' }) + '.'
  past "$text If sound keeps cutting out, turn off Audio enhancements (Settings > System > Sound > the device) and update the sound driver from the PC maker."
}
finish
