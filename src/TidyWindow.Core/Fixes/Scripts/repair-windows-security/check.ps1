# Checks the Windows Security app, its services, UI lockdown policies, recent crashes and shared components. Nothing is changed.
#use apps-inspect
$pkg = app 'Microsoft.SecHealthUI'
if (-not $pkg) {
  say 'Microsoft.SecHealthUI is not registered for this account.'
  problem 'The Windows Security app is not registered for your account.'
} else {
  $why = appProblem $pkg
  if ($why) {
    say "Microsoft.SecHealthUI $($pkg.Version): $why."
    problem 'The Windows Security app is damaged.'
  } else {
    say "Microsoft.SecHealthUI $($pkg.Version) is registered."
    good 'The Windows Security app is registered and healthy.'
  }
}

$isServer = ((Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions' -ErrorAction SilentlyContinue).ProductType -ne 'WinNT')
$otherAv = @()
if (-not $isServer) {
  try {
    foreach ($av in @(CimCmdlets\Get-CimInstance -Namespace 'root/SecurityCenter2' -ClassName AntiVirusProduct -ErrorAction Stop)) {
      if ($av.displayName -and $av.displayName -notlike '*Defender*' -and (($av.productState -band 0x1000) -ne 0)) { $otherAv += $av.displayName }
    }
  } catch { }
}
if ($otherAv.Count -gt 0) { say ('Another active antivirus is registered: ' + ($otherAv -join ', ') + '.') }

$secSvc = service 'SecurityHealthService'
if ($secSvc) {
  if ($secSvc.StartType -eq 'Disabled') {
    say 'Service SecurityHealthService is Disabled.'
    maybe 'Windows Security Service is turned off; a policy or another antivirus may have turned it off.'
  } elseif ($secSvc.Status -eq 'Running') {
    good 'Windows Security Service is running.'
  } else {
    say 'Windows Security Service is not running now. Windows starts it when it is needed.'
  }
}

$wsc = service 'wscsvc'
if ($wsc) {
  if ($wsc.Status -eq 'Running') {
    good 'Security Center is running.'
  } elseif ($isServer -or $otherAv.Count -gt 0) {
    say "Service wscsvc (Security Center) is $($wsc.Status) ($($wsc.StartType)); left alone because this PC runs Windows Server or another antivirus."
  } elseif ($wsc.StartType -eq 'Disabled') {
    say 'Service wscsvc (Security Center) is Disabled.'
    problem 'Security Center is turned off, so Windows cannot start it.'
  } else {
    say "Service wscsvc (Security Center) is $($wsc.Status)."
    problem 'Security Center should be running but is stopped.'
  }
}

$polRoot = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender Security Center'
if (Microsoft.PowerShell.Management\Test-Path -LiteralPath $polRoot) {
  $locked = @()
  foreach ($sub in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $polRoot -ErrorAction SilentlyContinue)) {
    $props = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $sub.PSPath -ErrorAction SilentlyContinue
    if ($props -and $props.UILockdown -eq 1) { $locked += $sub.PSChildName }
    if ($props -and $props.HideSystray -eq 1) {
      say "Policy $polRoot\Systray\HideSystray = 1."
      maybe 'A Windows policy hides the Windows Security tray icon.'
    }
  }
  if ($locked.Count -gt 0) {
    say ('Policy UILockdown = 1 on: ' + ($locked -join ', ') + '.')
    problem ('A Windows policy hides parts of Windows Security (' + ($locked -join ', ') + ').')
    next 'Ask your administrator or clear the Windows Security policy; repairing the app cannot override it.'
  }
}

$span = period 7
$crashed = @(crashDetails @('SecHealthUI.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("SecHealthUI.exe crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) { problem "The Windows Security app crashed $($crashed.Count) times $span." }
  else { maybe "The Windows Security app crashed once $span." }
}

checkFrameworks @('Microsoft.VCLibs.140.00', 'Microsoft.UI.Xaml.2.8') $true
finish
