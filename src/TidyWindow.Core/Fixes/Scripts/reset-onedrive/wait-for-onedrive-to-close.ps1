# Waits up to 10 seconds for OneDrive to finish closing after a shutdown request.
#use say
$limit = [DateTime]::UtcNow.AddSeconds(10)
while ((Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $limit) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1 }
if (Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue) { say 'OneDrive is still closing after 10 seconds. Going on anyway.' }
else { say 'OneDrive is closed.' }
exit 0
