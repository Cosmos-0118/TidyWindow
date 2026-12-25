# Stops the print service so its queue can be emptied. One that does not answer within 15 seconds is ended, and Windows starts it again.
$ErrorActionPreference = 'Stop'
try {
  $service = Microsoft.PowerShell.Management\Get-Service -Name spooler -ErrorAction SilentlyContinue
  if (-not $service) { 'The print service is not on this PC, so there is nothing to stop.'; exit 4 }
  $job = $null
  if ($service.Status -ne 'Stopped') {
    # The stop request runs in its own job: it blocks for about a minute when the service does not answer, and the process is ended after 15 seconds instead.
    $job = Microsoft.PowerShell.Core\Start-Job -ScriptBlock { Microsoft.PowerShell.Management\Stop-Service -Name spooler -Force -WarningAction SilentlyContinue }
    $limit = [DateTime]::UtcNow.AddSeconds(15)
    while ((Microsoft.PowerShell.Management\Get-Process -Name spoolsv -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $limit) {
      if ($job.State -eq 'Failed') {
        $problem = $job.ChildJobs[0].JobStateInfo.Reason.Message
        'Windows would not stop the print service: ' + $problem
        if ($problem -match 'Cannot open|denied') { 'This needs administrator rights.'; exit 1 }
        break
      }
      Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1
    }
  }
  if (-not (Microsoft.PowerShell.Management\Get-Process -Name spoolsv -ErrorAction SilentlyContinue)) {
    if ($job) { Microsoft.PowerShell.Core\Remove-Job -Job $job -Force -ErrorAction SilentlyContinue }
    'The print service is stopped.'; exit 0
  }
  'The print service did not stop within 15 seconds, so it is being ended. Windows starts it again in a few seconds.'
  Microsoft.PowerShell.Management\Stop-Process -Name spoolsv -Force
  $limit = [DateTime]::UtcNow.AddSeconds(15)
  while ((Microsoft.PowerShell.Management\Get-Process -Name spoolsv -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $limit) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1 }
  if (Microsoft.PowerShell.Management\Get-Process -Name spoolsv -ErrorAction SilentlyContinue) { 'The print service is still running after being ended.'; exit 1 }
  # Removed last: with a service that does not answer, the job is still waiting for it until its process is gone.
  if ($job) { Microsoft.PowerShell.Core\Remove-Job -Job $job -Force -ErrorAction SilentlyContinue }
  'The print service was ended.'
} catch { 'Could not stop the print service: ' + $_.Exception.Message; exit 1 }
