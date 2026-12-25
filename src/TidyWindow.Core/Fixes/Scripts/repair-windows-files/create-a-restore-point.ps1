# Makes a restore point before the repair, and says truthfully whether Windows made one.
#use say
$before = @(Microsoft.PowerShell.Management\Get-ComputerRestorePoint -ErrorAction SilentlyContinue)
$known = @($before | Microsoft.PowerShell.Core\ForEach-Object { $_.SequenceNumber })
# Windows only warns when it refuses a second restore point within 24 hours, so the list is compared before and after.
Microsoft.PowerShell.Management\Checkpoint-Computer -Description 'TidyWindow: before repairing Windows files' -RestorePointType MODIFY_SETTINGS -WarningVariable skipped -WarningAction SilentlyContinue
$added = @(Microsoft.PowerShell.Management\Get-ComputerRestorePoint -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $known -notcontains $_.SequenceNumber })
if ($added.Count -gt 0) { say 'Restore point created.'; exit 0 }
if ($skipped) { say "$skipped" }
$latest = $before | Microsoft.PowerShell.Utility\Sort-Object SequenceNumber | Microsoft.PowerShell.Utility\Select-Object -Last 1
if ($latest) {
  $made = [Management.ManagementDateTimeConverter]::ToDateTime($latest.CreationTime)
  if (([DateTime]::Now - $made).TotalHours -lt 24) { say ('No new restore point was needed. Windows allows one every 24 hours, and the one named ' + $latest.Description + ' was made on ' + $made.ToString('f') + '. You can go back to that one.'); exit 0 }
}
say 'Windows did not create a restore point. System Protection is probably off for the system drive, or the space for restore points is full. Turn it on with the Create a restore point fix, or in System Properties > System Protection.'
exit 1
