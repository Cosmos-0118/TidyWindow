#use net
# Shared read-only network diagnostics helpers: Wi-Fi detection and signal, safe IP config, WinHTTP/policy proxies, ping bursts and HTTP connecttest probes.
function wifiAdapters([string]$status = '') {
  @(adapters $status | Microsoft.PowerShell.Core\Where-Object { $_.PhysicalMediaType -like '*802.11*' -or $_.InterfaceDescription -match 'Wi-Fi|Wireless|WLAN|802\.11' })
}
function adapterIpConfig($adapter) {
  try { NetTCPIP\Get-NetIPConfiguration -InterfaceIndex $adapter.ifIndex -ErrorAction SilentlyContinue } catch { }
}
# Language-neutral Wi-Fi signal bars (0..5) and SSID from WinRT NetworkInformation. Returns $null when unavailable or not connected.
function wifiSignal {
  try {
    $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime]
    $profiles = @([Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles())
    foreach ($p in $profiles) {
      if ($p.IsWlanConnectionProfile -and $p.GetNetworkConnectivityLevel().ToString() -ne 'None') {
        $ssid = ''; try { $ssid = $p.WlanConnectionProfileDetails.GetConnectedSsid() } catch { }
        return [pscustomobject]@{ Bars = [int]$p.GetSignalBars(); Ssid = $ssid; Level = $p.GetNetworkConnectivityLevel().ToString() }
      }
    }
  } catch { }
  return $null
}
# Reads the WinHTTP proxy string from the binary registry blob; empty string when direct.
function winHttpProxy {
  $blob = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name WinHttpSettings -ErrorAction SilentlyContinue).WinHttpSettings
  if ($blob -and $blob.Length -gt 16 -and ($blob[8] -band 2) -ne 0) {
    $size = [BitConverter]::ToInt32($blob, 12)
    if ($size -gt 0 -and $blob.Length -ge 16 + $size) { return [System.Text.Encoding]::ASCII.GetString($blob, 16, $size) }
  }
  return ''
}
# Reads proxy policies from the given registry hives (pass @('HKLM') in machine scripts, @('HKLM','HKCU') in user scripts).
function proxyPolicies([string[]]$hives = @('HKLM')) {
  $list = @()
  foreach ($hive in $hives) {
    $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ($hive + ':\SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings') -ErrorAction SilentlyContinue
    if ($p -and ($p.ProxyEnable -or $p.ProxyServer -or $p.AutoConfigURL)) {
      $list += [pscustomobject]@{ Hive = $hive; Enable = $p.ProxyEnable; Server = [string]$p.ProxyServer; Pac = [string]$p.AutoConfigURL }
    }
  }
  return $list
}
# Parses a proxy string (host:port, http://host:port, or http=host:port;https=...) and checks whether at least one endpoint answers on TCP.
function testProxyPort([string]$proxyText, [int]$wait = 2500) {
  if (-not $proxyText) { return $false }
  $parts = @($proxyText -split ';' | Microsoft.PowerShell.Core\ForEach-Object { $_.Trim() } | Microsoft.PowerShell.Core\Where-Object { $_ })
  foreach ($part in $parts) {
    $v = $part -replace '^[a-zA-Z]+=', ''
    if ($v -notmatch '^[a-zA-Z]+://') { $v = 'http://' + $v }
    try {
      $u = [uri]$v
      $port = if ($u.Port -gt 0) { $u.Port } else { 8080 }
      if ($u.Host -and (tcpAnswers $u.Host $port $wait)) { return $true }
    } catch { }
  }
  return $false
}
# Sends a small burst of ICMP pings and returns Sent, Received, LossPct, AvgMs and MaxMs.
function pingStats([string]$target, [int]$count = 4, [int]$timeout = 1000) {
  $ping = [System.Net.NetworkInformation.Ping]::new()
  $rtts = @()
  try {
    for ($i = 0; $i -lt $count; $i++) {
      try {
        $r = $ping.Send($target, $timeout)
        if ($r.Status -eq 'Success') { $rtts += [int]$r.RoundtripTime }
      } catch { }
    }
  } finally { $ping.Dispose() }
  $recv = $rtts.Count
  $loss = [int][Math]::Round((($count - $recv) * 100.0) / $count)
  $avg = if ($recv -gt 0) { [int][Math]::Round(($rtts | Microsoft.PowerShell.Utility\Measure-Object -Average).Average) } else { -1 }
  $max = if ($recv -gt 0) { [int]($rtts | Microsoft.PowerShell.Utility\Measure-Object -Maximum).Maximum } else { -1 }
  [pscustomobject]@{ Sent = $count; Received = $recv; LossPct = $loss; AvgMs = $avg; MaxMs = $max }
}
# Probes an HTTP URL via System.Net.WebRequest without following redirects (for captive portal, clock skew, and PAC reachability).
function httpProbe([string]$url = 'http://www.msftconnecttest.com/connecttest.txt', [int]$timeout = 4000, [bool]$useSystemProxy = $true) {
  $res = [pscustomobject]@{ Ok = $false; Status = 0; Body = ''; Location = ''; ServerUtc = $null; Error = '' }
  try {
    $req = [System.Net.HttpWebRequest][System.Net.WebRequest]::Create($url)
    $req.Timeout = $timeout; $req.ReadWriteTimeout = $timeout; $req.AllowAutoRedirect = $false
    if ($useSystemProxy) { $req.Proxy = [System.Net.WebRequest]::GetSystemWebProxy() } else { $req.Proxy = $null }
    try { $resp = [System.Net.HttpWebResponse]$req.GetResponse() }
    catch [System.Net.WebException] {
      if ($_.Exception.Response) { $resp = [System.Net.HttpWebResponse]$_.Exception.Response }
      else { $res.Error = reason $_; return $res }
    }
    try {
      $res.Status = [int]$resp.StatusCode
      $res.Location = [string]$resp.Headers['Location']
      $dateHdr = $resp.Headers['Date']
      if ($dateHdr) { try { $res.ServerUtc = [DateTimeOffset]::Parse($dateHdr).UtcDateTime } catch { } }
      $sr = [IO.StreamReader]::new($resp.GetResponseStream())
      try { $raw = $sr.ReadToEnd(); if ($raw.Length -gt 512) { $raw = $raw.Substring(0, 512) }; $res.Body = $raw.Trim() } finally { $sr.Dispose() }
      $res.Ok = ($res.Status -ge 200 -and $res.Status -lt 300)
    } finally { $resp.Close() }
  } catch { $res.Error = reason $_ }
  return $res
}
# The network services that matter here. WLAN AutoConfig only counts on a PC that has Wi-Fi. Wrap the call in @( ).
function coreServices { 'Dhcp'; 'Wcmsvc'; if (@(wifiAdapters).Count -gt 0) { 'WlanSvc' }; 'NlaSvc' }
