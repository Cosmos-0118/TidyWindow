# Lists connected network folders and mapped drives for the current account and checks whether active connections are open. Nothing is changed.
#use say
$mappings = @(SmbShare\Get-SmbMapping -ErrorAction SilentlyContinue)
if ($mappings.Count -eq 0) {
  good 'No network folders or mapped drives are connected right now.'
  finish
}
$active = 0; $savedOnly = 0
foreach ($m in $mappings) {
  $label = if ($m.LocalPath) { $m.LocalPath + ' (' + $m.RemotePath + ')' } else { $m.RemotePath }
  say ($label + ': ' + $m.Status)
  if ($m.Status -eq 'OK' -or -not $m.LocalPath) { $active++ } else { $savedOnly++ }
}
if ($active -gt 0) {
  $text = $active.ToString() + ' network folder connection(s) are open'
  if (verifying) { problem ($text + ' and could not be disconnected.') } else { say ($text + '. They are disconnected next.') }
} else {
  say ($savedOnly.ToString() + ' saved mapped drive(s) are already disconnected and kept for when you reopen them.')
  good 'No active network folder connections remain.'
}
finish
