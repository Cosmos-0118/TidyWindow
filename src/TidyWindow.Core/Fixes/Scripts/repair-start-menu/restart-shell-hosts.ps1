# Closes the Start menu, taskbar and search hosts so Windows starts fresh copies of them.
#use say
$hosts = 'StartMenuExperienceHost', 'ShellExperienceHost', 'SearchHost', 'SearchApp', 'SearchUI', 'SystemSettings'
$running = @(Microsoft.PowerShell.Management\Get-Process -Name $hosts -ErrorAction SilentlyContinue)
if ($running.Count -eq 0) { say 'None of the Start menu or search hosts were running.'; exit 0 }
$names = @($running | Microsoft.PowerShell.Utility\Select-Object -ExpandProperty ProcessName -Unique)
foreach ($p in $running) {
  try { Microsoft.PowerShell.Management\Stop-Process -Id $p.Id -Force -ErrorAction Stop }
  catch { say ("Could not stop $($p.ProcessName): " + (reason $_)) }
}
Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2
say ('Restarted Start menu and search hosts: ' + ($names -join ', ') + '.')
exit 0
