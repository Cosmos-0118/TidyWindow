# Reads each drive's own counts: wear of an SSD, temperature, and reads or writes it could not correct. Needs administrator rights.
#use say
$read = 0
foreach ($disk in @(Storage\Get-PhysicalDisk)) {
  $c = $disk | Storage\Get-StorageReliabilityCounter -ErrorAction SilentlyContinue
  if (-not $c) { say ($disk.FriendlyName + ' does not report wear or error counts.'); continue }
  $read++
  say ($disk.FriendlyName + ': wear ' + $c.Wear + ' percent, temperature ' + $c.Temperature + ' C, ' + $c.PowerOnHours + ' hours on, uncorrected read errors ' + $c.ReadErrorsUncorrected + ', write errors ' + $c.WriteErrorsUncorrected + '.')
  if ($c.ReadErrorsUncorrected -gt 0 -or $c.WriteErrorsUncorrected -gt 0) { problem ($disk.FriendlyName + ' has lost data: it could not correct ' + ([long]$c.ReadErrorsUncorrected + [long]$c.WriteErrorsUncorrected) + ' read or write(s).'); next 'Back up what matters now and plan to replace this drive.' }
  if ($c.Wear -ge 90) { problem ($disk.FriendlyName + ' has used ' + $c.Wear + ' percent of its rated life.'); next 'Back up what matters and replace this drive soon.' }
  elseif ($c.Wear -ge 80) { maybe ($disk.FriendlyName + ' has used ' + $c.Wear + ' percent of its rated life.') }
  if ($c.Temperature -ge 70) { maybe ($disk.FriendlyName + ' is at ' + $c.Temperature + ' C, which is hot.'); next 'Check that the drive and the case get enough air.' }
}
if ($read -gt 0 -and $script:wrong -eq 0) { good 'No drive reports lost data or is nearly worn out.' }
finish
