# Verifies everything check-stack inspects after resetting the network stack: Winsock protocol and namespace catalogs,
# leftover third-party network filter drivers, core network services and connectivity. Nothing is changed.
#use net-diag, services

$msWinsock = @('mswsock.dll', 'rsvpsp.dll', 'napinsp.dll', 'pnrpnsp.dll', 'nlaapi.dll', 'nlansp_c.dll', 'winrnr.dll', 'wshbth.dll', 'mdnsnsp.dll', 'wshtcpip.dll')
$seenDll = @{}
foreach ($cat in 'Protocol_Catalog9\Catalog_Entries64', 'Protocol_Catalog9\Catalog_Entries') {
  $base = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinSock2\Parameters\' + $cat
  foreach ($entry in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $base -ErrorAction SilentlyContinue)) {
    $b = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $entry.PSPath -Name PackedCatalogItem -ErrorAction SilentlyContinue).PackedCatalogItem
    if (-not $b -or $b.Length -lt 260) { continue }
    $rawPath = ([System.Text.Encoding]::ASCII.GetString($b, 0, 260) -split [char]0)[0].Trim()
    if (-not $rawPath -or $seenDll.ContainsKey($rawPath.ToLowerInvariant())) { continue }
    $seenDll[$rawPath.ToLowerInvariant()] = $true
    $expanded = [Environment]::ExpandEnvironmentVariables($rawPath)
    if ($msWinsock -contains [IO.Path]::GetFileName($expanded).ToLowerInvariant()) { continue }
    if (-not [IO.File]::Exists($expanded)) { problem ('A broken network add-on (Winsock/LSP entry) still remains: ' + $rawPath) }
  }
}
foreach ($cat in 'NameSpace_Catalog5\Catalog_Entries64', 'NameSpace_Catalog5\Catalog_Entries') {
  $base = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinSock2\Parameters\' + $cat
  foreach ($entry in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $base -ErrorAction SilentlyContinue)) {
    $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $entry.PSPath -ErrorAction SilentlyContinue
    $rawPath = [string]$p.LibraryPath
    if (-not $rawPath -or $seenDll.ContainsKey($rawPath.ToLowerInvariant())) { continue }
    $seenDll[$rawPath.ToLowerInvariant()] = $true
    $expanded = [Environment]::ExpandEnvironmentVariables($rawPath)
    if ($msWinsock -contains [IO.Path]::GetFileName($expanded).ToLowerInvariant()) { continue }
    if (-not [IO.File]::Exists($expanded)) { problem ('A broken network add-on (Winsock namespace provider) still remains: ' + $rawPath + ' (' + $p.DisplayString + ').') }
  }
}

$filterRoot = 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e974-e325-11ce-bfc1-08002be10318}'
foreach ($fk in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $filterRoot -ErrorAction SilentlyContinue)) {
  $fp = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $fk.PSPath -ErrorAction SilentlyContinue
  $cid = [string]$fp.ComponentId
  if (-not $cid -or $cid -match '^(ms|vms|nt)_') { continue }
  $desc = if ($fp.Description -and -not $fp.Description.StartsWith('@')) { [string]$fp.Description } else { $cid }
  $ndi = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath (Microsoft.PowerShell.Management\Join-Path $fk.PSPath 'Ndi') -ErrorAction SilentlyContinue
  $svcName = if ($ndi -and $ndi.Service) { [string]$ndi.Service } else { '' }
  $missingDriver = $false
  if ($svcName) {
    $svcKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Services\' + $svcName) -ErrorAction SilentlyContinue
    if (-not $svcKey) { $missingDriver = $true }
    elseif ($svcKey.ImagePath) {
      $img = ([string]$svcKey.ImagePath).Trim('"')
      if ($img -match '^\\SystemRoot\\') { $img = $env:SystemRoot + '\' + $img.Substring(12) }
      elseif ($img -match '^system32\\') { $img = $env:SystemRoot + '\' + $img }
      elseif ($img -match '^\\\?\?\\') { $img = $img.Substring(4) }
      if (-not [IO.File]::Exists($img)) { $missingDriver = $true }
    }
  }
  if ($missingDriver) {
    blocked ('A removed VPN or antivirus left its network filter behind: ' + $desc + '.')
    next ('A reset does not remove ' + $desc + '. Install that program again and uninstall it properly, or remove it in the properties of the network adapter.')
  }
}

foreach ($name in @(coreServices)) {
  $s = service $name
  if (-not $s) { continue }
  if ($s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is still turned off.') 'enable' }
  elseif ($s.StartType -eq 'Automatic' -and $s.Status -ne 'Running') { problem ($s.DisplayName + ' should be running but is stopped.') 'enable' }
}

$up = @(adapters 'Up')
if ($up.Count -gt 0 -and -not (internetAnswers)) {
  say 'The internet does not answer yet; the Winsock and TCP/IP reset finishes after Windows restarts.'
}

if ($script:wrong -eq 0) {
  good 'The Winsock catalog, filter drivers and core network services look clean.'
}
next 'Restart Windows to finish, then re-enter any fixed IP address or VPN settings if needed.'
finish
