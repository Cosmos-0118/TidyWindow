# Tells whether the Windows Installer service itself is badly registered or has been failing to start, which registering it again
# repairs.
#use say, msi
if (@(installerFaults).Count -gt 0 -or @(installerStartFailures | Microsoft.PowerShell.Core\Where-Object { $_.TimeCreated -gt [DateTime]::Now.AddDays(-1) }).Count -gt 0) { say 'The Windows Installer service is registered again.'; exit 1 }
say 'The Windows Installer service is registered properly.'
