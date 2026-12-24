# Reads the counters behind Task Manager's graphs (processor, memory, disk, network), found by their numbers because their names are
# translated, and looks for counter sets that are switched off. Nothing is changed.
#use say
$strings = @((Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Perflib\CurrentLanguage' -Name Counter -ErrorAction SilentlyContinue).Counter)
$names = @{}
for ($i = 0; $i + 1 -lt $strings.Count; $i += 2) { $names[$strings[$i]] = $strings[$i + 1] }
foreach ($provider in 'PerfOS', 'PerfDisk', 'PerfProc', 'PerfNet') {
  $off = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$provider\Performance" -ErrorAction SilentlyContinue).'Disable Performance Counters'
  if ($off -gt 0) { problem ('The performance counters of ' + $provider + ' are switched off in the registry.') }
}
$probes = @(
  @{ What = 'processor'; Set = '238'; Instance = '(_total)'; Counter = '6' }
  @{ What = 'memory'; Set = '4'; Instance = ''; Counter = '24' }
  @{ What = 'disk'; Set = '234'; Instance = '(_total)'; Counter = '200' }
  @{ What = 'network'; Set = '510'; Instance = '(*)'; Counter = '388' }
)
$failed = @()
foreach ($probe in $probes) {
  if (-not $names[$probe.Set] -or -not $names[$probe.Counter]) { $failed += $probe.What; continue }
  $path = '\' + $names[$probe.Set] + $probe.Instance + '\' + $names[$probe.Counter]
  try { $null = Microsoft.PowerShell.Diagnostics\Get-Counter -Counter $path -ErrorAction Stop } catch { $failed += $probe.What }
}
if ($names.Count -eq 0) { problem 'The list of performance counter names is missing, so no program can read any counter.' }
elseif ($failed.Count -gt 0) { problem ('These counters cannot be read: ' + ($failed -join ', ') + '. Task Manager and monitoring tools show blank graphs for them.') }
else { good 'The processor, memory, disk and network counters can be read.' }
if ($script:wrong) { next 'If it is still so after this fix, restart Windows and check again.' }
finish
