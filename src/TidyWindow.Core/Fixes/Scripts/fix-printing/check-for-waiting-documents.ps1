# Looks whether any document is waiting in a print queue, which is what emptying the queue would cancel.
#use printing
$spooler = Microsoft.PowerShell.Management\Get-Service -Name spooler -ErrorAction SilentlyContinue
if (-not $spooler -or $spooler.Status -ne 'Running') { say 'The print service is not running, so its queue cannot be read.'; finish }
$jobs = askPrinting 'Win32_PrintJob'
if ($null -eq $jobs) { say 'The print service does not answer, so its queue cannot be read.'; exit 1 }
if (@($jobs).Count -eq 0) { say 'No document is waiting, so there is nothing to cancel.'; finish }
say "$(@($jobs).Count) document(s) are waiting and will be cancelled."
exit 1
