# Switches each sound chip, USB headset and HDMI audio device off and on again, so Windows looks for them and the headphone jack afresh. Virtual sound drivers are left alone.
#use restart-device
$real = '^(HDAUDIO|INTELAUDIO|USB|PCI|ACPI|SOUNDWIRE)\\'
$found = @(PnpDevice\Get-PnpDevice -Class MEDIA -PresentOnly -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { [int]$_.ConfigManagerErrorCode -ne 22 -and $_.InstanceId -notlike 'ROOT\*' -and $_.InstanceId -match $real })
if ($found.Count -eq 0) { say 'No sound hardware that is switched on was found.'; finish }
foreach ($device in $found) {
  $name = deviceName $device
  $was = [int]$device.ConfigManagerErrorCode
  if (restartDevice $device) { if ($was -ne 0) { fixed "$name works again." } else { say "$name is back." } }
  else { problem "$name does not work after being switched off and on." }
}
finish
