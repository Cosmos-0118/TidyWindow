# Asks WMI the questions programs ask it: about Windows, the computer, its processes and its services. Nothing is changed.
#use say, services
$s = service 'Winmgmt'
if (-not $s) { problem 'The Windows Management Instrumentation service is missing.'; next 'Run Repair Windows system files.'; exit 1 }
if ($s.StartType -eq 'Disabled') { problem 'The Windows Management Instrumentation service is turned off, so nothing can use WMI.' 'enable'; exit 1 }
$failed = @()
foreach ($class in 'Win32_OperatingSystem', 'Win32_ComputerSystem', 'Win32_Process', 'Win32_Service', 'Win32_LogicalDisk') {
  try { if (@(CimCmdlets\Get-CimInstance -ClassName $class -OperationTimeoutSec 20).Count -eq 0) { $failed += "$class (no answer)" } }
  catch { $code = ''; if ($_.Exception.HResult) { $code = ' 0x{0:X8}' -f $_.Exception.HResult }; $failed += "$class ($(reason $_)$code)" }
}
if ($failed.Count -eq 0) { good 'WMI answers the questions programs ask it.' }
else { problem ('WMI does not answer about ' + $failed.Count + ' of 5 things: ' + $failed[0] + '.'); next 'Restart Windows and run this fix again. If it still fails, run Repair Windows system files.' }
finish
