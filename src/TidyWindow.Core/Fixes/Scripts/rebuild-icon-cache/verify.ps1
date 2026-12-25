# Verifies that File Explorer came back and that Windows recreated fresh icon cache files. Nothing is changed.
#use say
$dir = [IO.Path]::Combine($env:LOCALAPPDATA, 'Microsoft\Windows\Explorer')
$limit = [DateTime]::UtcNow.AddSeconds(10)
$fresh = @()
while ([DateTime]::UtcNow -lt $limit) {
  $explorer = @(Microsoft.PowerShell.Management\Get-Process -Name explorer -ErrorAction SilentlyContinue)
  if ([IO.Directory]::Exists($dir)) {
    $fresh = @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $dir -Filter 'iconcache_*.db' -Force -ErrorAction SilentlyContinue | Microsoft.PowerShell.Core\Where-Object { $_.LastWriteTime -gt [DateTime]::Now.AddMinutes(-2) })
  }
  if ($explorer.Count -gt 0 -and $fresh.Count -gt 0) { break }
  Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1
}
$explorer = @(Microsoft.PowerShell.Management\Get-Process -Name explorer -ErrorAction SilentlyContinue)
if ($explorer.Count -eq 0) {
  problem 'File Explorer did not come back after the rebuild.'
  next 'Press Ctrl+Shift+Esc to open Task Manager, choose Run new task, type explorer.exe and press Enter.'
} else {
  good 'File Explorer is running.'
}
if ($fresh.Count -gt 0) {
  $sum = ($fresh | Microsoft.PowerShell.Utility\Measure-Object -Property Length -Sum).Sum
  say ("Fresh icon cache files on disk: $($fresh.Count) files, $([math]::Round($sum / 1MB, 2)) MB.")
  good 'Windows recreated fresh icon cache files.'
} else {
  maybe 'Windows has not written fresh icon cache files yet. Open a few folders or sign out and back in if any icon still looks wrong.'
}
finish
