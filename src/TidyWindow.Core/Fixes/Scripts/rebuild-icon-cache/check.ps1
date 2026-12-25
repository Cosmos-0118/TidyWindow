# Inspects the size and age of the icon and thumbnail cache files. Windows does not log wrong or blank icons, so this reports what is on disk before rebuilding. Nothing is changed.
#use say
$legacy = [IO.Path]::Combine($env:LOCALAPPDATA, 'IconCache.db')
$dir = [IO.Path]::Combine($env:LOCALAPPDATA, 'Microsoft\Windows\Explorer')
say 'Windows does not record wrong or blank icons in a log, so this check inspects the cache files on disk and lets the rebuild run.'
if ([IO.File]::Exists($legacy)) {
  $info = [IO.FileInfo]::new($legacy)
  say ("Legacy IconCache.db: $([math]::Round($info.Length / 1KB, 1)) KB, last updated $($info.LastWriteTime.ToString('yyyy-MM-dd HH:mm')).")
} else {
  say 'Legacy IconCache.db is not present (normal on modern Windows 10 and 11).'
}
$icons = if ([IO.Directory]::Exists($dir)) { @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $dir -Filter 'iconcache_*.db' -Force -ErrorAction SilentlyContinue) } else { @() }
$thumbs = if ([IO.Directory]::Exists($dir)) { @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $dir -Filter 'thumbcache_*.db' -Force -ErrorAction SilentlyContinue) } else { @() }
if ($icons.Count -eq 0) {
  problem 'No iconcache_*.db files were found in the Explorer cache folder.'
} else {
  $sum = ($icons | Microsoft.PowerShell.Utility\Measure-Object -Property Length -Sum).Sum
  $newest = ($icons | Microsoft.PowerShell.Utility\Sort-Object LastWriteTime -Descending | Microsoft.PowerShell.Utility\Select-Object -First 1).LastWriteTime
  $oldest = ($icons | Microsoft.PowerShell.Utility\Sort-Object LastWriteTime | Microsoft.PowerShell.Utility\Select-Object -First 1).LastWriteTime
  say ("Icon caches: $($icons.Count) files, $([math]::Round($sum / 1MB, 2)) MB (modified $($oldest.ToString('yyyy-MM-dd')) to $($newest.ToString('yyyy-MM-dd HH:mm'))).")
  $empty = @($icons | Microsoft.PowerShell.Core\Where-Object { $_.Length -eq 0 })
  if ($empty.Count -gt 0) { problem "$($empty.Count) icon cache files are empty (0 bytes)." }
  if ($sum -gt 512MB) { maybe "Icon cache files are unusually large ($([math]::Round($sum / 1MB, 0)) MB)." }
}
if ($thumbs.Count -gt 0) {
  $tsum = ($thumbs | Microsoft.PowerShell.Utility\Measure-Object -Property Length -Sum).Sum
  say ("Thumbnail caches: $($thumbs.Count) files, $([math]::Round($tsum / 1MB, 2)) MB.")
} else {
  say 'No thumbnail cache files were found.'
}
finish
