# Reads whether Windows can make restore points: a policy that turns System Restore off, whether System Protection is on, the
# services it needs and the free space. After creating one it also confirms that it is there. Nothing is changed.
#use say, services
$policy = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore' -ErrorAction SilentlyContinue
if ($policy.DisableSR -eq 1) { problem 'A policy turns System Restore off, so no restore point can be made.'; next 'If this is your own PC, undo the tool or policy that turned System Restore off.' }
$settings = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore' -ErrorAction SilentlyContinue
$off = $null -ne $settings.RPSessionInterval -and $settings.RPSessionInterval -eq 0
if ($off) { maybe 'System Protection is off, so Windows keeps no restore points to go back to.' 'protect' }
foreach ($name in 'VSS', 'swprv') {
  $s = service $name
  if ($s -and $s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, and restore points need it.'); next ('Open services.msc and set ' + $s.DisplayName + ' to Manual.') }
}
$free = ([IO.DriveInfo]::new($env:SystemDrive)).AvailableFreeSpace
if ($free -lt 2GB) { maybe 'Less than 2 GB is free on the system drive, so a restore point may not fit.'; next 'Free space with the Cleanup page.' }
if (-not (verifying)) {
  if ($script:wrong -eq 0) { good 'Nothing stops Windows from making restore points.' }
  # Off may be on purpose, so it is not a problem; the exit code lets the run turn it on when its option says so.
  if ($script:wrong -or $off) { exit 1 }
  exit 0
}
$points = @(Microsoft.PowerShell.Management\Get-ComputerRestorePoint -ErrorAction Stop)
$latest = $points | Microsoft.PowerShell.Utility\Sort-Object SequenceNumber | Microsoft.PowerShell.Utility\Select-Object -Last 1
if (-not $latest) { problem 'Windows has no restore point at all.' }
else {
  $made = [Management.ManagementDateTimeConverter]::ToDateTime($latest.CreationTime)
  if (([DateTime]::Now - $made).TotalHours -lt 24) { good ('You can go back to the restore point "' + $latest.Description + '" of ' + $made.ToString('g') + '. Windows keeps ' + $points.Count + ' in all.'); finish }
  problem ('The newest restore point is from ' + $made.ToString('d') + ', so none was made now.')
}
next 'Open System Properties > System Protection, check that protection is on for the system drive, give it some disk space there, and run this again.'
finish
