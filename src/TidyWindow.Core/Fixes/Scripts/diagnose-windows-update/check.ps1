# Reads every update that failed in the last 30 days and has not installed since, and says what each error code means and what to
# do about it. Nothing is changed.
#use say, update
updateBlockers
$failed = @(failedUpdates 30)
if ($failed.Count -eq 0) { good ('No update is recorded as failing ' + (period 30) + ' without installing later.') }
foreach ($update in @($failed | Microsoft.PowerShell.Utility\Select-Object -First 6)) {
  $why = updateError $update.Code
  $times = 'once'; if ($update.Count -gt 1) { $times = "$($update.Count) times" }
  $text = $update.Name + ' failed ' + $times + ', last on ' + $update.Last.ToString('d') + ', with ' + $update.Code + ': ' + $why.Why + '.'
  # One old failure, or an app update from the Store, often sorts itself out.
  if (-not $update.Store -and ($update.Count -ge 2 -or $update.Last -gt [DateTime]::Now.AddDays(-7))) { problem $text } else { maybe $text }
  next (updateNext $why.Kind $update.Title)
}
if ($failed.Count -gt 6) { say ([string]($failed.Count - 6) + ' more failed updates are not listed.') }
finish
