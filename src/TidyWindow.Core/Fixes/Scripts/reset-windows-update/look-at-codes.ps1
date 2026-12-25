# Tells whether a recent failed update's error code points at the update database or the signature store, which the light reset
# does not touch.
#use say, update
$database = @(failedUpdates 14 | Microsoft.PowerShell.Core\Where-Object { -not $_.Store -and (updateError $_.Code).Kind -eq 'database' -and -not (beforeTheDatabase $_.Last) })
if ($database.Count -gt 0) { say ('The error ' + $database[0].Code + ' points at the update database or signature store, so those are reset too.'); exit 1 }
say 'No recent error points at the update database or signature store.'
