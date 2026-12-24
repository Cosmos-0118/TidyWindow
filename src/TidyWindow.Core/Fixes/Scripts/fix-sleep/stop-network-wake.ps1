# Stops network adapters, and nothing else, from waking the PC. Turn it back on in Device Manager, on the adapter's Power Management tab.
#use say, wake
$devices = @(armedOfClass 'Net')
if ($devices.Count -eq 0) { say 'No network adapter is allowed to wake the PC, so nothing was changed.'; exit 0 }
$bad = 0
foreach ($name in $devices) {
  & "$env:SystemRoot\System32\powercfg.exe" /devicedisablewake "$name"
  if ($LASTEXITCODE -eq 0) { say ($name + ' may no longer wake the PC.') } else { say ('Windows did not change ' + $name + '.'); $bad++ }
}
exit $(if ($bad) { 1 } else { 0 })
