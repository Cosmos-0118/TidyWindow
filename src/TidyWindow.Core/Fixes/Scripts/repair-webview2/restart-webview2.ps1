# Restarts hung msedgewebview2.exe processes when the WebView2 Runtime installation is intact; if the runtime itself is missing or damaged, directs the user to Microsoft's installer without downloading anything.
#use say
$guid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$keys = @(
  @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\$guid"; Fallback = "${env:ProgramFiles(x86)}\Microsoft\EdgeWebView\Application" },
  @{ Path = "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\$guid"; Fallback = "$env:ProgramFiles\Microsoft\EdgeWebView\Application" },
  @{ Path = "HKCU:\Software\Microsoft\EdgeUpdate\Clients\$guid"; Fallback = "$env:LOCALAPPDATA\Microsoft\EdgeWebView\Application" }
)
$exeOk = $false
foreach ($k in $keys) {
  $item = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $k.Path -ErrorAction SilentlyContinue
  if ($item -and $item.pv -and "$($item.pv)".Trim() -ne '' -and "$($item.pv)".Trim() -ne '0.0.0.0') {
    $loc = if ($item.location) { [string]$item.location } else { $k.Fallback }
    $exe = [IO.Path]::Combine($loc, "$($item.pv)".Trim(), 'msedgewebview2.exe')
    if ([IO.File]::Exists($exe)) { $exeOk = $true; break }
  }
}
if (-not $exeOk) {
  say 'WebView2 Runtime files are missing or damaged and cannot be repaired offline.'
  next 'Install the Microsoft Edge WebView2 Runtime (Evergreen Standalone Installer) from https://developer.microsoft.com/microsoft-edge/webview2/ or run: winget install Microsoft.EdgeWebView2Runtime'
  exit 1
}
$procs = @(Microsoft.PowerShell.Management\Get-Process -Name msedgewebview2 -ErrorAction SilentlyContinue)
if ($procs.Count -eq 0) {
  say 'No WebView2 host processes were running.'
  exit 0
}
$stopped = 0
foreach ($p in $procs) {
  try { Microsoft.PowerShell.Management\Stop-Process -Id $p.Id -Force -ErrorAction Stop; $stopped++ }
  catch { }
}
Microsoft.PowerShell.Utility\Start-Sleep -Seconds 2
say "Restarted $stopped WebView2 host processes so web-based windows can reload cleanly."
exit 0
