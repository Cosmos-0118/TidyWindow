# Stops mice and touchpads, and nothing else, from waking the PC; the keyboard and power button still do. Turn it back on in Device
# Manager, on the mouse's Power Management tab.
#use say, wake
$devices = @(armedOfClass 'Mouse')
if ($devices.Count -eq 0) { say 'No mouse is allowed to wake the PC, so nothing was changed.'; exit 0 }
$bad = 0
foreach ($name in $devices) {
  & "$env:SystemRoot\System32\powercfg.exe" /devicedisablewake "$name"
  if ($LASTEXITCODE -eq 0) { say ($name + ' may no longer wake the PC.') } else { say ('Windows did not change ' + $name + '.'); $bad++ }
}
exit $(if ($bad) { 1 } else { 0 })
