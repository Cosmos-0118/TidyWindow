# Gives a drive letter to a healthy volume on a USB drive or memory card that has none. Nothing on it is changed.
#use say
$given = 0
foreach ($disk in @(Storage\Get-Disk | Microsoft.PowerShell.Core\Where-Object { "$($_.BusType)" -in 'USB', 'SD', 'MMC', '1394' -and -not $_.IsOffline -and -not $_.IsReadOnly })) {
  foreach ($part in @(Storage\Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue)) {
    if ($part.IsSystem -or $part.IsHidden -or $part.NoDefaultDriveLetter -or "$($part.Type)" -notin 'Basic', 'IFS', 'FAT32', 'FAT32 XINT13', 'FAT16', 'Huge', 'XINT13') { continue }
    if ([int][char]$part.DriveLetter -ne 0) { continue }
    $volume = $part | Storage\Get-Volume -ErrorAction SilentlyContinue
    if (-not $volume -or "$($volume.FileSystemType)" -notin 'NTFS', 'FAT32', 'FAT', 'exFAT', 'ReFS' -or "$($volume.HealthStatus)" -ne 'Healthy') { continue }
    try {
      Storage\Add-PartitionAccessPath -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber -AssignDriveLetter -ErrorAction Stop
      $letter = (Storage\Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber).DriveLetter
      if ([int][char]$letter -ne 0) { $given++; fixed "$($disk.FriendlyName) is now drive ${letter}:" }
    } catch { say "Could not give $($disk.FriendlyName) a letter: $(reason $_)" }
  }
}
if ($given -eq 0) { say 'No volume was given a letter.' }
finish
