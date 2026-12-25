# Looks whether Windows sees a game controller at all, whether it reports an error, and whether the input services run or keep crashing.
#use services, devices, events
$entries = @(CimCmdlets\Get-CimInstance -ClassName Win32_PnPEntity -ErrorAction SilentlyContinue)
# By hardware numbers, not names, which are translated: XInput devices (IG_) and HID joysticks and gamepads (usage 4 and 5).
$pads = @($entries | Microsoft.PowerShell.Core\Where-Object {
  $_.PNPDeviceID -notlike 'ROOT\*' -and ($_.PNPClass -eq 'XnaComposite' -or $_.PNPClass -eq 'XboxComposite' -or $_.PNPDeviceID -match 'IG_\d\d' -or @($_.HardwareID) -match 'HID_DEVICE_UP:0001_U:000[45]$')
})
foreach ($pad in $pads) {
  $code = [int]$pad.ConfigManagerErrorCode
  if ($code -eq 0) { good "Windows sees a controller: $($pad.Name)." }
  elseif ($code -eq 22) { maybe "$($pad.Name) is switched off in Device Manager." }
  else { problem "$($pad.Name) has an error (code $code). $(deviceHint $code)" }
}
if ($pads.Count -eq 0) {
  say 'Windows sees no game controller right now.'
  next 'Connect the controller with a cable that carries data (some only charge), or pair it under Settings > Bluetooth & devices. If Windows still does not see it, restarting services cannot help: try another cable or port.'
}
foreach ($name in 'hidserv', 'GameInputSvc') {
  $service = service $name
  if (-not $service) { continue }
  # GameInput is often turned off on purpose to stop it crashing, so the option to turn it on is never ticked for it.
  if ($service.StartType -eq 'Disabled') { if ($name -eq 'hidserv') { maybe ($service.DisplayName + ' is turned off.') 'enable' } else { maybe ($service.DisplayName + ' is turned off.') } }
  else { say "$($service.DisplayName): $($service.Status)" }
}
$crashes = @(serviceStops 'GameInputSvc', 'GameInputRedistService')
if ($crashes.Count -eq 0) { $crashes = @(programCrashes 'GameInputSvc.exe', 'GameInputRedistService.exe') }
if ($crashes.Count -gt 0) {
  $text = "Microsoft GameInput crashed $($crashes.Count) time(s) $(period 7)."
  past "$text Install all Windows updates and restart. If it keeps crashing, uninstall Microsoft GameInput under Settings > Apps > Installed apps; games that need it install it again."
}
finish
