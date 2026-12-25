# Switches on physical Wi-Fi and Ethernet adapters that are disabled. Virtual and VPN adapters are left alone.
#use net
$off = @(adapters 'Disabled')
if ($off.Count -eq 0) { say 'No Wi-Fi or Ethernet adapter is switched off.'; exit 0 }
$failed = 0
foreach ($adapter in $off) {
  try { NetAdapter\Enable-NetAdapter -Name $adapter.Name -Confirm:$false; fixed ($adapter.Name + ' was turned off and is now turned on.') }
  catch { $failed++; say ('Could not switch on ' + $adapter.Name + ': ' + (reason $_)) }
}
if ($failed -gt 0) { exit 1 }
exit 0
