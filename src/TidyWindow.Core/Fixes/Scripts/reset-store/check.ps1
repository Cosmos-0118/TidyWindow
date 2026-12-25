# Checks the Microsoft Store apps, required services, Store policy, recent crashes, deployment errors, DNS, system proxy and clock service. Nothing is changed.
#use apps-inspect, net
$store = app 'Microsoft.WindowsStore'
if (-not $store) {
  say 'Microsoft.WindowsStore is not registered for this account.'
  problem 'The Microsoft Store app is not registered for your account.'
} else {
  $why = appProblem $store
  if ($why) {
    say "Microsoft.WindowsStore $($store.Version): $why."
    problem 'The Microsoft Store app is damaged.'
  } else {
    say "Microsoft.WindowsStore $($store.Version) is registered."
    good 'The Microsoft Store app is registered and healthy.'
  }
}
$purchase = app 'Microsoft.StorePurchaseApp'
if (-not $purchase) {
  say 'Microsoft.StorePurchaseApp is not registered for this account.'
  problem 'The Store Purchase app is not registered for your account.'
} else {
  $why = appProblem $purchase
  if ($why) {
    say "Microsoft.StorePurchaseApp $($purchase.Version): $why."
    problem 'The Store Purchase app is damaged.'
  } else {
    say "Microsoft.StorePurchaseApp $($purchase.Version) is registered."
  }
}

$pol = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\WindowsStore' -ErrorAction SilentlyContinue
if ($pol -and $pol.RemoveWindowsStore -eq 1) {
  say 'Policy HKLM:\SOFTWARE\Policies\Microsoft\WindowsStore\RemoveWindowsStore = 1.'
  blocked 'A Windows policy turns off the Microsoft Store on this PC.'
  next 'Ask your administrator or clear the policy that disables the Microsoft Store; clearing the cache cannot override it.'
}

checkOnDemandService 'InstallService'
checkOnDemandService 'ClipSVC'
checkOnDemandService 'AppXSvc'

$w32 = service 'w32time'
if ($w32 -and $w32.StartType -eq 'Disabled') {
  say 'Service w32time (Windows Time) is Disabled.'
  say 'The Windows Time service is turned off, which can stop the Microsoft Store from connecting (0x80131500).'
  next 'Run Fix the clock or turn Windows Time back on in Services.'
}

$up = @(adapters 'Up')
if ($up.Count -gt 0) {
  if (-not (nameResolves 'storeedgefd.dsx.mp.microsoft.com')) {
    if (internetAnswers) {
      say 'DNS lookup for storeedgefd.dsx.mp.microsoft.com failed while the internet answered.'
      say 'This PC could not look up the address of the Microsoft Store, which gives errors 0x80131500 and 0x80072EFD.'
      next 'Run Fix DNS and websites not loading.'
    } else {
      maybe 'The internet is not reachable right now, so Microsoft Store connectivity could not be tested.'
    }
  } else {
    good 'The Microsoft Store server address can be looked up.'
  }
}

$winhttp = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -Name WinHttpSettings -ErrorAction SilentlyContinue).WinHttpSettings
if ($winhttp -and $winhttp.Length -gt 12 -and ($winhttp[8] -band 3) -eq 3) {
  say 'WinHttpSettings has a manual system proxy enabled.'
  maybe 'A system proxy is set, which can cause Microsoft Store 0x80131500 or 0x80072EFD errors. Run Turn off a stuck proxy or Reset the network stack if you do not use one.'
}

$span = period 7
$crashed = @(crashDetails @('WinStore.App.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("WinStore.App.exe crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) { problem "The Microsoft Store crashed $($crashed.Count) times $span." }
  else { maybe "The Microsoft Store crashed once $span." }
}

$appxErrs = @(appxDeployErrors @('WindowsStore', 'StorePurchaseApp') 7)
if ($appxErrs.Count -gt 0) {
  $total = 0
  foreach ($e in $appxErrs) { $total += $e.Count }
  foreach ($e in ($appxErrs | Microsoft.PowerShell.Utility\Select-Object -First 3)) {
    $meaning = decodeAppError $e.Code
    $extra = if ($meaning) { " ($meaning)" } else { '' }
    say "AppX deployment error $($e.Code) x$($e.Count)${extra}: $($e.Text)"
  }
  maybe "Windows recorded $total Microsoft Store deployment errors $span."
}
finish
