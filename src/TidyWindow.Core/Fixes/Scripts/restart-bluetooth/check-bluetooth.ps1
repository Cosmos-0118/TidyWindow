# Looks at Airplane Mode, the Bluetooth services, the Bluetooth adapter and its on/off switch, and paired devices that report an error.
#use services, devices, net
# The switch in Settings > Bluetooth & devices, as Windows itself reports it: On, Off or nothing when it cannot be read.
function radioSwitch {
  try {
    [void][Reflection.Assembly]::LoadWithPartialName('System.Runtime.WindowsRuntime')
    $null = [Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Microsoft.PowerShell.Core\Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Microsoft.PowerShell.Utility\Select-Object -First 1
    $task = $asTask.MakeGenericMethod([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]]).Invoke($null, @([Windows.Devices.Radios.Radio]::GetRadiosAsync()))
    if ($task.Wait(5000)) { foreach ($radio in $task.Result) { if ("$($radio.Kind)" -eq 'Bluetooth') { return "$($radio.State)" } } }
  } catch { }
}
$all = @(PnpDevice\Get-PnpDevice -Class Bluetooth -PresentOnly -ErrorAction SilentlyContinue)
# BTH instances are paired devices and Windows' own parts; the adapter is what is left.
$adapters = @($all | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -notlike 'BTH*' -and -not (virtualDevice $_) })
if ($adapters.Count -eq 0) {
  say 'Windows lists no Bluetooth adapter.'
  $unknown = @(brokenDevices | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'USB\VID_0000*' })
  if ($unknown.Count -gt 0) { maybe 'A USB device that Windows cannot identify is connected. It may be the Bluetooth radio.' }
  next 'If this PC should have Bluetooth: check that it is switched on in the BIOS, install the Bluetooth driver from the PC maker, or plug the USB adapter into another port. Shut down fully and switch off the power for a minute if it vanished after sleep.'
  finish
}
$airplane = airplaneMode
if ($airplane) { maybe 'Airplane Mode is on, which switches Bluetooth off.'; next 'Turn off Airplane Mode in Settings > Network & internet (or with the airplane key on the keyboard).' }
$service = service 'bthserv'
if (-not $service) { problem 'The Bluetooth Support Service is not on this PC.' }
elseif ($service.StartType -eq 'Disabled') { problem 'The Bluetooth Support Service is turned off, so Bluetooth cannot work.' 'enable' }
else { say "Bluetooth Support Service: $($service.Status)" }
foreach ($name in 'BthAvctpSvc', 'BTAGService') {
  $other = service $name
  if ($other -and $other.StartType -eq 'Disabled') { maybe ($other.DisplayName + ' is turned off, so headset sound or buttons may not work.') 'enable' }
}
$working = 0
foreach ($device in $adapters) {
  $name = deviceName $device
  $code = [int]$device.ConfigManagerErrorCode
  if ($code -eq 0) { $working++; good "Bluetooth adapter $name reports no error." }
  elseif ($code -eq 22) { maybe "Bluetooth adapter $name is switched off in Device Manager." 'adapter'; next 'To switch it on, run Restart Bluetooth with the option to turn the adapter off and on.' }
  else { problem "Bluetooth adapter $name has an error (code $code). $(deviceHint $code)" 'adapter' }
}
if (-not $airplane -and $working -gt 0 -and (radioSwitch) -eq 'Off') { maybe 'Bluetooth is switched off in Settings.'; next 'Switch Bluetooth on in Settings > Bluetooth & devices.' }
foreach ($device in @($all | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'BTH*' -and [int]$_.ConfigManagerErrorCode -notin 0, 22 })) {
  problem "$(deviceName $device) reports an error (code $([int]$device.ConfigManagerErrorCode))."
  next "Remove $(deviceName $device) under Settings > Bluetooth & devices, then pair it again."
}
finish
