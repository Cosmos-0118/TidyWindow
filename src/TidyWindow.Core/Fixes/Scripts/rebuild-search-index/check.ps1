# Checks Windows Search: whether its service may run, whether it keeps crashing, whether it recorded a damaged database, and
# whether the index answers a search. Nothing is changed.
#use say, services, search
$s = service 'WSearch'
if (-not $s) { say 'Windows Search is not installed on this PC.'; exit 0 }
if ($s.StartType -eq 'Disabled') { maybe 'Windows Search is turned off (its startup type is Disabled). Some tools do that on purpose; search then only finds files slowly.'; next 'If you want indexed search, open services.msc, set Windows Search to Automatic and start it, then run this again.'; exit 0 }
if (verifying) {
  # A service that was just started, or a new database, needs a moment before it answers.
  $until = [DateTime]::UtcNow.AddSeconds(60)
  do { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 5; $s.Refresh() } while (($s.Status -ne 'Running' -or 'yes', 'empty' -notcontains (askIndex)) -and [DateTime]::UtcNow -lt $until)
}
$up = [Diagnostics.Stopwatch]::GetTimestamp() / [Diagnostics.Stopwatch]::Frequency
$damage = indexDamage
if ($damage) { problem ('Windows Search recorded a damaged index on ' + $damage.TimeCreated.ToString('g') + ' and has not built a new one since.') }
$worst = [Math]::Max(@(serviceStops 'WSearch' 7).Count, @(programCrashes 'SearchIndexer.exe' 7).Count)
if ($worst -ge 3) { problem ('Windows Search crashed ' + $worst + ' times ' + (period 7) + '.') }
elseif ($worst -gt 0) { maybe ('Windows Search crashed ' + $worst + ' time(s) ' + (period 7) + '.') }
if ($s.Status -ne 'Running') {
  # It is set to start a while after Windows, so just after a start it is not missing yet.
  if ((verifying) -or ($s.StartType -eq 'Automatic' -and $up -gt 600)) { problem 'Windows Search is not running although it should be.'; next 'Restart Windows and run this fix again. If it still fails, run Repair Windows system files.' } else { say 'Windows Search is not running at the moment.' }
} else {
  $answer = askIndex
  if ($answer -eq 'yes') { good 'Windows Search is running and its index answers a search.' }
  elseif ($answer -eq 'empty') { maybe 'The index answers but holds nothing yet. It may still be building.' 'rebuild'; next 'Leave the PC on for a while. Settings > Privacy & security > Searching Windows shows the progress.' }
  else { problem ('The index does not answer a search: ' + $answer) }
}
if (([IO.DriveInfo]::new($env:SystemDrive)).AvailableFreeSpace -lt 2GB) { maybe 'Less than 2 GB is free on the system drive; Windows Search pauses when space runs out.'; next 'Free space with the Cleanup page.' }
finish
