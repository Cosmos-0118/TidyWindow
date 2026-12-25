# Checks whether Microsoft Edge WebView2 Runtime is installed and intact, inspects recent crashes, Edge Update services and graphics driver health. Nothing is changed.
#use apps-inspect
$guid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$keys = @(
  @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\$guid"; Scope = 'machine'; Fallback = "${env:ProgramFiles(x86)}\Microsoft\EdgeWebView\Application" },
  @{ Path = "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\$guid"; Scope = 'machine'; Fallback = "$env:ProgramFiles\Microsoft\EdgeWebView\Application" },
  @{ Path = "HKCU:\Software\Microsoft\EdgeUpdate\Clients\$guid"; Scope = 'user'; Fallback = "$env:LOCALAPPDATA\Microsoft\EdgeWebView\Application" }
)
$found = $null
foreach ($k in $keys) {
  $item = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $k.Path -ErrorAction SilentlyContinue
  if ($item -and $item.pv -and "$($item.pv)".Trim() -ne '' -and "$($item.pv)".Trim() -ne '0.0.0.0') {
    $loc = if ($item.location) { [string]$item.location } else { $k.Fallback }
    $found = [pscustomobject]@{ Version = "$($item.pv)".Trim(); Location = $loc; Scope = $k.Scope }
    break
  }
}

$installNext = 'Install the Microsoft Edge WebView2 Runtime (Evergreen Standalone Installer) from https://developer.microsoft.com/microsoft-edge/webview2/ or run: winget install Microsoft.EdgeWebView2Runtime'
if (-not $found) {
  say "EdgeUpdate client key $guid is missing or has no valid pv version."
  problem 'Microsoft Edge WebView2 Runtime is not installed on this PC (Teams, new Outlook and Widgets need it).'
  next $installNext
} else {
  say "WebView2 Runtime $($found.Version) is registered ($($found.Scope) install at $($found.Location))."
  $exe = [IO.Path]::Combine($found.Location, $found.Version, 'msedgewebview2.exe')
  if (-not [IO.File]::Exists($exe)) {
    say "Missing file: $exe."
    problem 'Microsoft Edge WebView2 Runtime files are missing.'
    next $installNext
  } else {
    $vi = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $fileVer = if ($vi.ProductVersion) { $vi.ProductVersion.Trim() } else { $vi.FileVersion.Trim() }
    if ($fileVer -ne $found.Version -and -not $fileVer.StartsWith($found.Version)) {
      say "Version mismatch: registered $($found.Version), msedgewebview2.exe reports $fileVer."
      problem 'Microsoft Edge WebView2 Runtime files do not match the installed version.'
      next $installNext
    } else {
      good 'Microsoft Edge WebView2 Runtime is installed and intact.'
    }
  }
}

checkOnDemandService 'edgeupdate'
checkOnDemandService 'edgeupdatem'

$span = period 7
$crashed = @(crashDetails @('msedgewebview2.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("msedgewebview2.exe crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) { problem "Web-based app windows crashed $($crashed.Count) times $span." }
  else { maybe "Web-based app windows crashed once $span." }
  if ($mods -match '(d3d|dxgi|nv|igd|amd|ati|vulkan|libgles)') {
    next 'The crash points to graphics acceleration. Update your graphics driver or turn off hardware acceleration in the affected app.'
  }
} else {
  good "No WebView2 crashes were recorded $span."
}

$gpus = @(PnpDevice\Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue)
$badGpu = @($gpus | Microsoft.PowerShell.Core\Where-Object { $_.ConfigManagerErrorCode -ne 0 })
if ($badGpu.Count -gt 0) {
  $names = ($badGpu | Microsoft.PowerShell.Core\ForEach-Object { "$($_.FriendlyName) (Code $($_.ConfigManagerErrorCode))" }) -join ', '
  say "Display adapter error: $names."
  problem 'A graphics adapter reports an error, which often causes blank or black web-based windows.'
  next 'Update or reinstall your graphics driver, or run Find devices with problems.'
} elseif ($gpus.Count -gt 0 -and @($gpus | Microsoft.PowerShell.Core\Where-Object { $_.FriendlyName -notlike '*Basic Display*' }).Count -eq 0) {
  maybe 'Windows is running on the basic display driver, which can cause blank or slow web-based windows. Install your graphics driver.'
}
finish
