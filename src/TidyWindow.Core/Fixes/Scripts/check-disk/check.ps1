# Looks for the signs of a failing drive or a damaged file system: the health Windows reports for each drive and volume, free space,
# and the disk and file system errors in the System log. Nothing is changed.
#use say, events
$backup = 'Copy the files you cannot lose to another drive now, then test the drive with its maker''s tool and replace it if that confirms the fault.'
$chkdsk = 'Open an administrator Command Prompt, run chkdsk C: /f (use the letter of the drive named), answer Y, and restart so Windows repairs it.'
$disks = @(Storage\Get-PhysicalDisk -ErrorAction SilentlyContinue)
foreach ($disk in $disks) {
  $state = @($disk.OperationalStatus) -join ', '
  if ("$($disk.HealthStatus)" -in 'Unhealthy', 'Warning' -or $state -match 'Predictive|Failed|Lost') { problem ('Windows reports the drive ' + $disk.FriendlyName + ' as ' + $disk.HealthStatus + ' (' + $state + ').'); next $backup }
  else { good ('Drive ' + $disk.FriendlyName + ' (' + $disk.MediaType + ') reports itself healthy.') }
}
foreach ($volume in @(Storage\Get-Volume -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.DriveLetter -and $_.DriveType -eq 'Fixed' })) {
  $state = @($volume.OperationalStatus) -join ', '
  if ("$($volume.HealthStatus)" -in 'Unhealthy', 'Warning' -or $state -match 'Full Repair|Spot Fix|Scan Needed') { problem ('Windows says drive ' + $volume.DriveLetter + ': needs checking (' + $state + ').'); next $chkdsk }
}
$free = ([IO.DriveInfo]::new($env:SystemDrive)).AvailableFreeSpace
if ($free -lt 2GB) { problem ('Only ' + [Math]::Round($free / 1GB, 1) + ' GB is free on ' + $env:SystemDrive + ', which makes Windows slow and unreliable.'); next 'Free space with the Cleanup page.' }
elseif ($free -lt 10GB) { maybe ([string][Math]::Round($free / 1GB, 1) + ' GB is free on ' + $env:SystemDrive + ', which is getting low.') }

# Disk errors name the drive as \Device\Harddisk2, the number Windows gives it now. A number with no drive is likely a stick since unplugged.
function driveOf($entry) {
  foreach ($p in $entry.Properties) { if ("$($p.Value)" -match 'Harddisk(\d+)') { $n = $matches[1]; $d = $disks | Microsoft.PowerShell.Core\Where-Object { "$($_.DeviceId)" -eq $n }; if ($d) { return @{ Name = $d.FriendlyName; Present = $true } }; return @{ Name = "number $n"; Present = $false } } }
  @{ Name = 'a drive'; Present = $true }
}
function diskErrors([int]$id, [int]$atLeast, [string]$what, [switch]$serious) {
  $found = @(recent 'System' 'disk' @($id) 30 200)
  if ($found.Count -eq 0) { return }
  foreach ($group in @($found | Microsoft.PowerShell.Utility\Group-Object { (driveOf $_).Name })) {
    $drive = driveOf $group.Group[0]
    $text = 'Windows recorded ' + $group.Count + ' ' + $what + ' on drive ' + $drive.Name + ' ' + (period 30) + '.'
    if ($serious -and $drive.Present -and $group.Count -ge $atLeast) { problem $text; next $backup }
    elseif ($group.Count -ge $atLeast -or $serious) { maybe $text }
  }
}
diskErrors 52 1 'warning(s) that the drive expects to fail' -serious
diskErrors 7 1 'bad block error(s)' -serious
diskErrors 11 5 'controller error(s)' -serious
diskErrors 153 5 'retried read or write(s), which a bad cable or a weak drive causes,'
diskErrors 51 5 'paging error(s)'
foreach ($driver in 'storahci', 'stornvme') {
  $resets = @(recent 'System' $driver @(129) 30 50)
  if ($resets.Count -ge 3) { maybe ('The storage driver ' + $driver + ' had to reset a drive ' + $resets.Count + ' times ' + (period 30) + ', which shows as freezes.'); next 'Update the storage driver and the drive''s firmware from the PC or drive maker.' }
}
# Ntfs 55 says damage was found; a later 98 with state 0 for the same volume says it has since been found healthy.
$damage = @(@(recent 'System' 'Ntfs' @(55) 30 20) + @(recent 'System' 'Microsoft-Windows-Ntfs' @(55) 30 20))
$seen = @{}
foreach ($state in @(recent 'System' 'Microsoft-Windows-Ntfs' @(98) 30 200)) {
  $name = "$(eventValue $state 'DriveName')"
  if ($seen[$name]) { continue }
  $seen[$name] = $state
  if ("$(eventValue $state 'CorruptionActionState')" -ne '0') { problem ('Windows says the file system on ' + $name + ' needs checking.'); next $chkdsk }
}
foreach ($group in @($damage | Microsoft.PowerShell.Utility\Group-Object { "$($_.Properties[0].Value)" })) {
  $name = $group.Name; $newest = @($group.Group | Microsoft.PowerShell.Utility\Sort-Object TimeCreated -Descending)[0]
  $later = $seen[$name]
  if ($later -and $later.TimeCreated -gt $newest.TimeCreated) { maybe ('File system damage was recorded on ' + $name + ' on ' + $newest.TimeCreated.ToString('d') + '; Windows has found the volume healthy since.') }
  else { problem ('Windows found damage in the file system of ' + $name + ' on ' + $newest.TimeCreated.ToString('d') + '.'); next $chkdsk }
}
if ($script:wrong -eq 0) { good 'No sign of a failing drive or a damaged file system in what Windows recorded.' }
finish
