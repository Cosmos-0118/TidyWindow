#use apps, events, services
# Shared read-only inspection helpers for the Apps tab: crash and hang details, on-demand service checks, framework checks, AppX log errors and Microsoft-sourced error code meanings.
function crashDetails([string[]]$programs, [int]$days = 7) {
  $filter = @{ LogName = 'Application'; ProviderName = 'Application Error'; Id = 1000; StartTime = (since $days) }
  $out = @()
  try {
    foreach ($e in @(Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $filter -MaxEvents 300 -ErrorAction Stop)) {
      $exe = [string]$e.Properties[0].Value
      if ($programs -contains $exe) {
        $mod = if ($e.Properties.Count -gt 3) { [string]$e.Properties[3].Value } else { '' }
        $out += [pscustomobject]@{ App = $exe; Module = $mod; Time = $e.TimeCreated }
      }
    }
  } catch { }
  return $out
}
function hangDetails([string[]]$programs, [int]$days = 7) {
  $filter = @{ LogName = 'Application'; ProviderName = 'Application Hang'; Id = 1002; StartTime = (since $days) }
  $out = @()
  try {
    foreach ($e in @(Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $filter -MaxEvents 150 -ErrorAction Stop)) {
      $exe = [string]$e.Properties[0].Value
      if ($programs -contains $exe) { $out += [pscustomobject]@{ App = $exe; Time = $e.TimeCreated } }
    }
  } catch { }
  return $out
}
function summarizeModules($items) {
  $mods = @($items | Microsoft.PowerShell.Core\Where-Object { $_.Module } | Microsoft.PowerShell.Utility\Group-Object Module | Microsoft.PowerShell.Utility\Sort-Object Count -Descending | Microsoft.PowerShell.Utility\Select-Object -First 3)
  if ($mods.Count -eq 0) { return '' }
  return (($mods | Microsoft.PowerShell.Core\ForEach-Object { "$($_.Name) ($($_.Count))" }) -join ', ')
}
# Services that Windows starts on demand or via trigger are legitimately Stopped when idle. Only Disabled is a problem.
function checkOnDemandService([string]$name, [string]$option = '') {
  $s = service $name
  if (-not $s) { return }
  if ($s.StartType -eq 'Disabled') {
    say "Service $name ($($s.DisplayName)) is Disabled."
    problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') $option
  } elseif ($s.Status -eq 'Running') {
    good ($s.DisplayName + ' is running.')
  } else {
    say ($s.DisplayName + ' is not running now. Windows starts it when it is needed.')
  }
}
# Plain-English meanings for Microsoft-documented error codes (sources named in each fix's sources list).
function decodeAppError([string]$code) {
  switch ($code.ToLowerInvariant()) {
    '0x80131500' { 'Microsoft Store could not reach its servers (often a proxy, wrong clock or network issue)' }
    '0x80072efd' { 'Could not connect to the server (check proxy, firewall or internet connection)' }
    '0x80072ee7' { 'The server name could not be resolved (DNS problem)' }
    '0x80072ee2' { 'The connection to the server timed out' }
    '0x80073cf9' { 'Package installation failed' }
    '0x80073d02' { 'The app is open and must be closed before it can be updated or registered' }
    '0x80073cfb' { 'Another version of the package is already installed' }
    '0x80073cf3' { 'Package failed a dependency or conflict check' }
    '0x8a15000f' { 'Data required by the source is missing' }
    '0x801901a0' { 'Server rejected a partial download (HTTP 416)' }
    '0x80073d26' { 'A conflicting version of the service extension is already installed' }
    '0x80070424' { 'The specified Windows service does not exist' }
    '0x87e00017' { 'The download or install could not be completed' }
    '0x80070490' { 'A required component or registration element was not found' }
    '0x80190001' { 'Unexpected server response during sign-in' }
    '0x800704cf' { 'The network location cannot be reached' }
    '0x80070426' { 'The sign-in service has not been started' }
    '1001'       { 'The sign-in broker failed ("Something went wrong")' }
    'caa50021'   { 'Work or school device registration failed' }
    'caa2000b'   { 'Sign-in was blocked by an organization or subscription setting' }
    default      { '' }
  }
}
function appxDeployErrors([string[]]$patterns, [int]$days = 7) {
  $filter = @{ LogName = 'Microsoft-Windows-AppXDeploymentServer/Operational'; Level = 2; StartTime = (since $days) }
  $byCode = @{}; $order = @()
  try {
    foreach ($e in @(Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $filter -MaxEvents 120 -ErrorAction Stop)) {
      $msg = [string]$e.Message
      if (-not $msg) { continue }
      $hit = $false
      foreach ($p in $patterns) { if ($msg -match $p) { $hit = $true; break } }
      if (-not $hit) { continue }
      $code = if ($msg -match '(0x[0-9A-Fa-f]{8})') { $Matches[1].ToLowerInvariant() } else { "event-$($e.Id)" }
      if (-not $byCode[$code]) {
        $byCode[$code] = [pscustomobject]@{ Code = $code; Count = 1; Text = $msg.Split([char]10)[0].Trim(); Time = $e.TimeCreated }
        $order += $code
      } else {
        $byCode[$code].Count++
      }
    }
  } catch { }
  $out = @()
  foreach ($c in $order) { $out += $byCode[$c] }
  return $out
}
function checkFrameworks([string[]]$prefixes, [bool]$requireVclibs = $false) {
  $bad = @(); $foundVclibs = $false
  foreach ($pre in $prefixes) {
    foreach ($pkg in @(Appx\Get-AppxPackage -Name "$pre*" -ErrorAction SilentlyContinue)) {
      if ($pkg.Name -like 'Microsoft.VCLibs.140.00*') { $foundVclibs = $true }
      $issue = appProblem $pkg
      if ($issue) { $bad += "$($pkg.Name) ($issue)" }
    }
  }
  if ($bad.Count -gt 0) {
    say ('Damaged framework packages: ' + (($bad | Microsoft.PowerShell.Utility\Select-Object -First 3) -join ', ') + '.')
    problem 'Some shared components that Windows apps depend on are damaged.'
    next 'Open the Microsoft Store and check Library > Get updates, or run Windows Update to restore them.'
  } elseif ($requireVclibs -and -not $foundVclibs) {
    say 'Framework package Microsoft.VCLibs.140.00 is not registered for this account.'
    problem 'A shared component that built-in Windows apps depend on is missing.'
    next 'Open the Microsoft Store and update your apps, or run Windows Update.'
  } else {
    say 'Shared app components look healthy.'
  }
}
