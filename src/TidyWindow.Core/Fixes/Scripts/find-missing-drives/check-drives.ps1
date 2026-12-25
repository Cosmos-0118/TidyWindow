# Looks at every drive Windows sees and says why one may not show up in File Explorer. Nothing on any drive is changed.
#use device-report
$disks = @(Storage\Get-Disk -ErrorAction Stop)
$outsideDisks = 0
$warn = 'Do not format or initialise it if it holds files you need.'
foreach ($disk in $disks) {
  $name = "Disk $($disk.Number), $($disk.FriendlyName) ($([Math]::Round($disk.Size / 1GB)) GB)"
  $outside = "$($disk.BusType)" -in 'USB', 'SD', 'MMC', '1394'
  if ($outside) { $outsideDisks++ }
  if ($disk.Size -eq 0) { say "$name is a reader with no card or disc in it."; continue }
  if ($disk.IsOffline) {
    if ($outside) { problem "$name is offline, so Windows shows nothing on it." } else { maybe "$name is offline." }
    next "Open Disk Management (right-click Start), right-click Disk $($disk.Number) and choose Online."
    continue
  }
  if ("$($disk.PartitionStyle)" -eq 'RAW') { problem "$name is not initialised: Windows finds no partition table on it."; next "$warn If it is new and empty: Disk Management > initialise it, then make a New Simple Volume."; continue }
  if ($disk.IsReadOnly) { problem "$name is read-only, so nothing on it can be changed."; next 'Check for a lock switch on the card or stick. A stick that turned read-only by itself is failing: copy the files off.' }
  $parts = @(Storage\Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue)
  if ($parts.Count -eq 0) { problem "$name has no partition: all of it is unallocated space."; next "$warn If it is empty: Disk Management > right-click the unallocated space > New Simple Volume."; continue }
  foreach ($part in $parts) {
    if ($part.IsSystem -or $part.IsHidden -or "$($part.Type)" -in 'Reserved', 'System', 'Recovery') { continue }
    $where = "$name, partition $($part.PartitionNumber)"
    if ("$($part.Type)" -eq 'Unknown') { maybe "$where is formatted for another system (Linux or Mac), which Windows cannot show."; next $warn; continue }
    $volume = $part | Storage\Get-Volume -ErrorAction SilentlyContinue
    $format = "$($volume.FileSystemType)"
    if (-not $volume -or $format -eq '' -or $format -eq 'Unknown') { problem "$where has no file system Windows can read (RAW). It may be damaged or locked with BitLocker."; next $warn; continue }
    if ([int][char]$part.DriveLetter -eq 0) {
      if ($outside) { problem "$where is healthy but has no drive letter, so File Explorer does not show it." }
      else { say "$where has no drive letter. On an internal disk that is often on purpose." ; next "To show it: Disk Management > right-click the volume > Change Drive Letter and Paths > Add." }
      continue
    }
    if ("$($volume.HealthStatus)" -ne 'Healthy') { problem "Drive $($part.DriveLetter): reports file system errors."; next 'Copy important files off it, then run Check the drive for errors.' }
    else { good "Drive $($part.DriveLetter): on $name is fine." }
  }
  $used = ($parts | Microsoft.PowerShell.Utility\Measure-Object -Property Size -Sum).Sum
  if ($outside -and ($disk.Size - $used) -gt 1GB) { say "$name also has $([Math]::Round(($disk.Size - $used) / 1GB)) GB of unallocated space." }
}
$hidden = [int](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer' -Name NoDrives -ErrorAction SilentlyContinue).NoDrives
if ($hidden -ne 0) {
  $letters = @(0..25 | Microsoft.PowerShell.Core\Where-Object { $hidden -band (1 -shl $_) } | Microsoft.PowerShell.Core\ForEach-Object { "$([char](65 + $_)):" })
  problem "A policy (NoDrives) hides these drive letters in File Explorer: $($letters -join ' ')."
  next 'On a work or school PC ask the administrator. On your own PC a tweak tool set this; turn it off there.'
}
if ((Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\USBSTOR' -Name Start -ErrorAction SilentlyContinue).Start -eq 4) { problem 'USB storage is switched off on this PC by a policy or a tool, so no USB stick or drive can show up.'; next 'On a work or school PC ask the administrator.' }
foreach ($device in @(brokenDevices | Microsoft.PowerShell.Core\Where-Object { $_.InstanceId -like 'USB*' -or $_.InstanceId -like 'SCSI\*' })) { reportDevice $device }
if ($outsideDisks -eq 0) {
  say 'Windows sees no USB drive or memory card.'
  next 'If one is plugged in: try another port without a hub, another cable, and another PC. A drive that no PC sees is broken or its enclosure is.'
}
finish
