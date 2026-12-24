#use say
function deviceName($device) { if ($device.FriendlyName) { $device.FriendlyName } else { $device.InstanceId } }
# Devices that are plugged in and report an error, optionally only of some kinds. One that is switched off (code 22) is not an error. Wrap the calls in @( ).
function brokenDevices([string[]]$classes) {
  PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -notin 0, 22 -and (-not $classes -or $classes -contains $_.Class) }
}
function disabledDevices([string[]]$classes) {
  PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -eq 22 -and (-not $classes -or $classes -contains $_.Class) }
}
# What to do about a Device Manager error code.
function deviceHint([int]$code) {
  switch ($code) {
    10 { 'It could not start. Reinstall or update its driver from the maker.' }
    19 { 'Its settings are damaged. Uninstall the device in Device Manager, then restart Windows so it is set up again.' }
    22 { 'It is switched off in Device Manager.' }
    28 { 'No driver is installed. Look under Windows Update > Advanced options > Optional updates, or get the driver from the PC or device maker.' }
    31 { 'Windows could not load a driver for it. Reinstall the driver from the maker.' }
    37 { 'Its driver could not start. Reinstall the driver from the maker, then restart Windows.' }
    39 { 'A driver file is damaged or missing. Reinstall the driver from the maker.' }
    41 { 'Windows loaded the driver but cannot find the device. Unplug it and plug it in again, or try another port.' }
    43 { 'The device stopped itself after a problem. Unplug it and plug it in again, try another port, and update its driver.' }
    45 { 'It is not connected. Plug it in again.' }
    47 { 'It was prepared for safe removal. Unplug it and plug it in again.' }
    52 { 'Windows cannot verify the signature of its driver. Install a signed driver from the maker.' }
    default { 'Open the device in Device Manager; the General tab explains the code.' }
  }
}
function deviceDriver([string]$id) {
  $read = { param($key) (PnpDevice\Get-PnpDeviceProperty -InstanceId $id -KeyName $key -ErrorAction SilentlyContinue).Data }
  $provider = & $read 'DEVPKEY_Device_DriverProvider'; $version = & $read 'DEVPKEY_Device_DriverVersion'
  if ($provider -or $version) { "$provider $version".Trim() } else { 'none' }
}
# Hours since Windows really started, when Fast Startup is on; otherwise 0. Shut down does not restart drivers while it is on, so a stuck one stays stuck.
function fastStartupHours {
  $on = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power' -Name HiberbootEnabled -ErrorAction SilentlyContinue).HiberbootEnabled
  if ($on -eq 1) { [int]([Diagnostics.Stopwatch]::GetTimestamp() / [Diagnostics.Stopwatch]::Frequency / 3600) } else { 0 }
}
# A device made by software (a virtual cable or adapter), which is never something to raise an alarm about.
function virtualDevice($device) { "$($device.InstanceId)" -match '^(ROOT|SWD)\\' }
