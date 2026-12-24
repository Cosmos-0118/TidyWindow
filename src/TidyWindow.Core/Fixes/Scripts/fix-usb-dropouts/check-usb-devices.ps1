# Looks for USB devices that report an error, errors of the USB controller itself, and devices that reconnected since Windows started.
#use device-report, events
if (verifying) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
$bad = @(brokenDevices | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'USB*' -or $_.InstanceId -like 'HID\*' })
foreach ($device in $bad) { reportDevice $device 'controllers' }
if ($bad.Count -eq 0) { good 'No USB device reports an error.' }
$errors = @(recent 'Microsoft-Windows-USB-USBXHCI-Operational' 'Microsoft-Windows-USB-USBXHCI' @(50) 7 200)
if ($errors.Count -gt 0) {
  past "The USB controller reported an error $($errors.Count) time(s) $(period 7), last on $($errors[0].TimeCreated.ToString('yyyy-MM-dd HH:mm')). If USB devices drop out or do not wake, install the newest chipset driver and BIOS from the PC or motherboard maker."
}
$started = [DateTime]::Now.AddSeconds(-[Diagnostics.Stopwatch]::GetTimestamp() / [Diagnostics.Stopwatch]::Frequency)
foreach ($device in @(PnpDevice\Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'USB\VID*' -and $_.InstanceId -notlike '*&MI_*' })) {
  $arrived = (PnpDevice\Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName 'DEVPKEY_Device_LastArrivalDate' -ErrorAction SilentlyContinue).Data
  if ($arrived -is [DateTime] -and $arrived -gt $started.AddMinutes(5)) { say "Connected after Windows started: $(deviceName $device) at $($arrived.ToString('HH:mm'))" }
}
finish
