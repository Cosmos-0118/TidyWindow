#use net-diag
function userProxy { Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue }
# True when the proxy typed in Settings is switched on and nothing answers there.
function manualProxyDead {
  $s = userProxy
  if (-not $s -or $s.ProxyEnable -ne 1) { return $false }
  -not ($s.ProxyServer -and (testProxyPort ([string]$s.ProxyServer) 2500))
}
# True when a proxy setup script is set and cannot be read.
function setupScriptDead {
  $s = userProxy
  if (-not $s -or -not $s.AutoConfigURL) { return $false }
  $pac = [string]$s.AutoConfigURL
  if ($pac -match '^file://') { try { return -not [IO.File]::Exists(([uri]$pac).LocalPath) } catch { return $true } }
  $answer = httpProbe $pac 3000 $false
  -not ($answer.Ok -and $answer.Body.Length -gt 0)
}
