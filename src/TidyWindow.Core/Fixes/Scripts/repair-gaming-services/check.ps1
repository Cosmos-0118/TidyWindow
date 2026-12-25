# Checks Gaming Services and Xbox apps, Gaming and Xbox services, required game drivers, and recent deployment or crash errors. Nothing is changed.
#use apps-inspect
$gs = app 'Microsoft.GamingServices'
$xbox = app 'Microsoft.GamingApp'
$id = app 'Microsoft.XboxIdentityProvider'
$bar = app 'Microsoft.XboxGamingOverlay'

if (-not $gs -and -not $xbox) {
  say 'Gaming Services and the Xbox app are not installed on this PC.'
  foreach ($drvName in 'xvdd', 'gameflt') {
    $drvKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$drvName" -ErrorAction SilentlyContinue
    if ($drvKey) { say "Driver $drvName is installed (Start=$($drvKey.Start))." }
  }
  $disabledXbox = @()
  foreach ($svcName in 'XblAuthManager', 'XblGameSave', 'XboxNetApiSvc') {
    $s = service $svcName
    if ($s -and $s.StartType -eq 'Disabled') { $disabledXbox += $s.DisplayName }
  }
  if ($disabledXbox.Count -gt 0) {
    say ('Xbox Live services are currently turned off: ' + ($disabledXbox -join ', ') + ' (normal if you do not use Xbox apps or turned them off on the Quiet page).')
  }
  exit 0
}

$anyBadPkg = $false
if (-not $gs) {
  $anyBadPkg = $true
  say 'Microsoft.GamingServices is not installed while Microsoft.GamingApp is present.'
  problem 'The Xbox app is installed, but Gaming Services is missing.'
  next 'Open the Microsoft Store, search for Gaming Services and install it; games and the Xbox app need it.'
} else {
  $why = appProblem $gs
  if ($why) {
    $anyBadPkg = $true
    say "Microsoft.GamingServices $($gs.Version): $why."
    problem 'Gaming Services is damaged.'
  } else {
    say "Microsoft.GamingServices $($gs.Version) is installed."
    good 'Gaming Services is installed and healthy.'
  }
}

foreach ($entry in @(
  @{ Pkg = $xbox; Title = 'Xbox app' },
  @{ Pkg = $id; Title = 'Xbox Identity Provider' },
  @{ Pkg = $bar; Title = 'Game Bar' }
)) {
  if (-not $entry.Pkg) { continue }
  $why = appProblem $entry.Pkg
  if ($why) {
    $anyBadPkg = $true
    say "$($entry.Pkg.Name) $($entry.Pkg.Version): $why."
    problem "$($entry.Title) is damaged."
  } else {
    say "$($entry.Title) ($($entry.Pkg.Name) $($entry.Pkg.Version)) is healthy."
  }
}

foreach ($svcName in 'GamingServices', 'GamingServicesNet') {
  $s = service $svcName
  if (-not $s) {
    if ($gs) {
      say "Service $svcName is missing (causes error 0x80070424)."
      problem 'A Gaming Services background service is missing (error 0x80070424).'
    }
  } elseif ($s.StartType -eq 'Disabled') {
    say "Service $svcName ($($s.DisplayName)) is Disabled."
    problem "$($s.DisplayName) is turned off, so games cannot install or launch."
  } elseif ($s.Status -ne 'Running' -and $svcName -eq 'GamingServices') {
    say "Service $svcName ($($s.DisplayName)) is $($s.Status)."
    problem "$($s.DisplayName) is stopped."
  } else {
    good "$($s.DisplayName) is $($s.Status.ToString().ToLowerInvariant())."
  }
}

foreach ($svcName in 'XblAuthManager', 'XblGameSave', 'XboxNetApiSvc') {
  checkOnDemandService $svcName 'enable'
}

$badDrv = @()
foreach ($drvName in 'xvdd', 'gameflt') {
  $drvKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$drvName" -ErrorAction SilentlyContinue
  if (-not $drvKey) {
    say "Kernel driver $drvName is missing."
    $badDrv += $drvName
  } elseif ($drvKey.Start -eq 4) {
    say "Kernel driver $drvName is disabled (Start = 4)."
    $badDrv += $drvName
  } else {
    say "Driver $drvName is installed and enabled."
  }
}
if ($badDrv.Count -gt 0) {
  problem 'A Windows gaming driver is missing or turned off, which blocks Xbox and Game Pass games.'
  next 'Reinstall Gaming Services from the Microsoft Store to restore the gaming drivers.'
}

$span = period 7
$appxErrs = @(appxDeployErrors @('GamingServices', 'Xbox', 'GamingApp') 7)
if ($appxErrs.Count -gt 0) {
  $total = 0
  foreach ($e in $appxErrs) { $total += $e.Count }
  foreach ($e in ($appxErrs | Microsoft.PowerShell.Utility\Select-Object -First 3)) {
    $meaning = decodeAppError $e.Code
    $extra = if ($meaning) { " ($meaning)" } else { '' }
    say "Gaming/Xbox deployment error $($e.Code) x$($e.Count)${extra}: $($e.Text)"
    if ($e.Code -eq '0x80073d26') { next 'If error 0x80073D26 persists, reinstall Gaming Services from the Microsoft Store or run the Microsoft Gaming Services Repair Tool.' }
    elseif ($e.Code -eq '0x87e00017') { next 'Check free space and permissions on your game install drive and check your internet connection (error 0x87e00017).' }
  }
  if ($total -ge 2 -or $anyBadPkg -or (verifying)) {
    problem "Windows recorded $total Gaming Services or Xbox install errors $span."
  } else {
    maybe "Windows recorded one Gaming Services or Xbox install error $span."
  }
}

$crashed = @(crashDetails @('GamingServices.exe', 'GamingServicesNet.exe', 'XboxPcApp.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("Xbox or Gaming Services crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) { problem "The Xbox app or Gaming Services crashed $($crashed.Count) times $span." }
  else { maybe "The Xbox app or Gaming Services crashed once $span." }
}
finish
