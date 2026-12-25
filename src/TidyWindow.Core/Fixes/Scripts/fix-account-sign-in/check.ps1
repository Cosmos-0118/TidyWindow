# Checks Web Account Manager, Microsoft Account Sign-in Assistant, Windows sign-in broker apps, TLS 1.2, system clock service, Microsoft sign-in server reachability and recent sign-in errors. Nothing is changed.
#use apps-inspect, net
checkOnDemandService 'TokenBroker' 'enable'
checkOnDemandService 'wlidsvc' 'enable'

$sysApps = "$env:SystemRoot\SystemApps"
foreach ($item in @(
  @{ Name = 'Microsoft.AAD.BrokerPlugin'; Title = 'Work and school account sign-in support'; Folder = "$sysApps\Microsoft.AAD.BrokerPlugin_cw5n1h2txyewy" },
  @{ Name = 'Microsoft.Windows.CloudExperienceHost'; Title = 'Microsoft account sign-in window'; Folder = "$sysApps\Microsoft.Windows.CloudExperienceHost_cw5n1h2txyewy" }
)) {
  $pkg = app $item.Name
  if (-not $pkg) {
    say "$($item.Name) is not registered for this account."
    if ([IO.File]::Exists((Microsoft.PowerShell.Management\Join-Path $item.Folder 'AppXManifest.xml'))) {
      problem "$($item.Title) is not registered for your account (causes error 1001 and sign-in failures)."
    } else {
      problem "$($item.Title) is missing from this PC."
    }
  } else {
    $why = appProblem $pkg
    if ($why) {
      say "$($item.Name) $($pkg.Version): $why."
      problem "$($item.Title) is damaged."
    } else {
      say "$($item.Name) $($pkg.Version) is registered."
      good "$($item.Title) is registered and healthy."
    }
  }
}

$tlsKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client' -ErrorAction SilentlyContinue
if ($tlsKey -and ($tlsKey.Enabled -eq 0 -or $tlsKey.DisabledByDefault -eq 1)) {
  say 'SCHANNEL TLS 1.2 Client is disabled in the registry.'
  problem 'Secure sign-in (TLS 1.2) is turned off for Windows apps, which blocks Microsoft account sign-in.'
  next 'Re-enable TLS 1.2 for Windows clients or ask your IT administrator.'
} else {
  good 'Secure sign-in (TLS 1.2) is not blocked.'
}

$w32 = service 'w32time'
if ($w32 -and $w32.StartType -eq 'Disabled') {
  say 'Service w32time (Windows Time) is Disabled.'
  say 'The Windows Time service is turned off, which can cause sign-in errors (0x80190001).'
  next 'Run Fix the clock so sign-in tokens match server time.'
}

$up = @(adapters 'Up')
if ($up.Count -gt 0) {
  $aadOk = (nameResolves 'login.microsoftonline.com') -and (tcpAnswers 'login.microsoftonline.com' 443 2500)
  $msaOk = (nameResolves 'login.live.com') -and (tcpAnswers 'login.live.com' 443 2500)
  if (-not $aadOk -and -not $msaOk) {
    if (internetAnswers) {
      say 'Could not resolve or connect on TCP 443 to login.microsoftonline.com or login.live.com.'
      problem 'This PC could not reach Microsoft sign-in servers (causes 0x800704cf and 0x80190001).'
      next 'Run Fix DNS and websites not loading or Turn off a stuck proxy.'
    } else {
      maybe 'The internet is not reachable right now, so Microsoft sign-in servers could not be tested.'
    }
  } else {
    good 'Microsoft sign-in servers are reachable.'
  }
}

$span = period 7
$crashed = @(crashDetails @('Microsoft.AAD.BrokerPlugin.exe', 'WWAHost.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("Sign-in broker crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) { problem "The Windows sign-in window crashed $($crashed.Count) times $span." }
  else { maybe "The Windows sign-in window crashed once $span." }
}

$aadFilter = @{ LogName = 'Microsoft-Windows-AAD/Operational'; Level = 2; StartTime = (since 7) }
try {
  $aadErrs = @(Microsoft.PowerShell.Diagnostics\Get-WinEvent -FilterHashtable $aadFilter -MaxEvents 30 -ErrorAction Stop)
  if ($aadErrs.Count -gt 0) {
    $codes = @()
    foreach ($e in $aadErrs) {
      $m = [string]$e.Message
      if ($m -match '(0x[0-9A-Fa-f]{8}|CAA[0-9A-Fa-f]{5})') { $codes += $Matches[1].ToLowerInvariant() }
    }
    $uniq = @($codes | Microsoft.PowerShell.Utility\Select-Object -Unique | Microsoft.PowerShell.Utility\Select-Object -First 3)
    foreach ($c in $uniq) {
      $meaning = decodeAppError $c
      if ($meaning) { say "Recent AAD sign-in log code ${c}: $meaning." }
      if ($c -eq 'caa50021') { next 'For error CAA50021, check Settings > Accounts > Access work or school and reconnect your work account if needed.' }
      elseif ($c -eq 'caa2000b') { next 'For error CAA2000B, contact your organization IT administrator to check your sign-in permissions.' }
    }
    if ($aadErrs.Count -ge 5) { maybe "Windows recorded $($aadErrs.Count) work or school sign-in errors $span." }
  }
} catch { }
finish
