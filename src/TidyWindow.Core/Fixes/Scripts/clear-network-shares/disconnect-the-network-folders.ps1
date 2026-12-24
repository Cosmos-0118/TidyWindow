# Disconnects active network folders and mapped drives for the current account without forgetting saved mapped drives or saved passwords.
#use say
$connections = @(SmbShare\Get-SmbMapping -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.Status -eq 'OK' -or -not $_.LocalPath })
if ($connections.Count -eq 0) { say 'No active network folders or drives are connected right now, so there is nothing to disconnect.'; exit 0 }
$failed = 0
foreach ($connection in $connections) {
  $remote = $connection.RemotePath
  try {
    if ($connection.LocalPath) {
      SmbShare\Remove-SmbMapping -LocalPath $connection.LocalPath -Force -ErrorAction Stop
      say ('Disconnected ' + $connection.LocalPath + ' (' + $remote + ').')
    } else {
      SmbShare\Remove-SmbMapping -RemotePath $remote -Force -ErrorAction Stop
      say ('Disconnected ' + $remote + '.')
    }
  } catch { $failed++; say ('Could not disconnect ' + $remote + ': ' + (reason $_)) }
}
if ($failed -gt 0) { exit 1 }
say 'Mapped drives are only disconnected, not forgotten: Windows reconnects them the next time you open them.'
exit 0
