# Lists every plugged in device that reports an error, with what the code means, the driver and where it is. Devices you switched off are only mentioned.
#use device-report
# A device Windows has just found again needs a moment before it says how it is.
if (verifying) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2 }
$bad = @(brokenDevices)
foreach ($device in $bad) { reportDevice $device }
foreach ($device in @(disabledDevices)) { say "Switched off on purpose or by a tool (code 22): $(deviceName $device)" }
if ($bad.Count -eq 0) { good 'No device reports an error.' }
else {
  if (@($bad | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -in 10, 31, 37, 39, 41, 43, 47 }).Count -gt 0) { next 'Run Restart devices with problems. If a device stays broken, install its driver from the maker.' }
  if (@($bad | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -eq 28 }).Count -gt 0) { next 'For a device with no driver (code 28): Windows Update > Advanced options > Optional updates, or the driver from the PC or device maker.' }
  $hours = fastStartupHours
  if ($hours -gt 24) { next "Fast Startup is on and Windows has not fully restarted for $hours hours. Use Restart, or shut down while holding Shift, then look again." }
}
finish
