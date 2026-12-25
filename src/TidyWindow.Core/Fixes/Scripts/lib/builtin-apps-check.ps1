#use apps-inspect
# Shared built-in Windows apps table and read-only health check (registration, status, recent crashes, shared components).
function builtinAppList {
  @(
    @{ Id = 'snipping-tool'; Name = 'Microsoft.ScreenSketch'; Title = 'Snipping Tool'; Exes = @('SnippingTool.exe', 'ScreenSketch.exe') },
    @{ Id = 'photos'; Name = 'Microsoft.Windows.Photos'; Title = 'Photos'; Exes = @('Photos.exe', 'Microsoft.Photos.exe') },
    @{ Id = 'calculator'; Name = 'Microsoft.WindowsCalculator'; Title = 'Calculator'; Exes = @('CalculatorApp.exe') },
    @{ Id = 'notepad'; Name = 'Microsoft.WindowsNotepad'; Title = 'Notepad'; Exes = @('Notepad.exe') },
    @{ Id = 'paint'; Name = 'Microsoft.Paint'; Title = 'Paint'; Exes = @('mspaint.exe') },
    @{ Id = 'terminal'; Name = 'Microsoft.WindowsTerminal'; Title = 'Windows Terminal'; Exes = @('WindowsTerminal.exe') },
    @{ Id = 'camera'; Name = 'Microsoft.WindowsCamera'; Title = 'Camera'; Exes = @('WindowsCamera.exe') }
  )
}
function checkBuiltinApps {
  $installed = 0; $missing = @(); $healthy = 0
  $span = period 7
  foreach ($entry in (builtinAppList)) {
    $pkg = app $entry.Name
    if (-not $pkg) { $missing += $entry.Title; continue }
    $installed++
    $why = appProblem $pkg
    $crashed = @(crashDetails $entry.Exes 7)
    if ($why) {
      say "$($entry.Name) $($pkg.Version): $why."
      problem "$($entry.Title) is damaged and may not open." $entry.Id
    } elseif ($crashed.Count -gt 0) {
      $mods = summarizeModules $crashed
      say ("$($entry.Title) crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
      if ($crashed.Count -ge 2 -or (verifying)) {
        problem "$($entry.Title) crashed $($crashed.Count) times $span." $entry.Id
      } else {
        maybe "$($entry.Title) crashed once $span." $entry.Id
      }
    } else {
      $healthy++
    }
  }
  if ($healthy -gt 0) { good "$healthy of $installed installed built-in Windows apps look healthy." }
  if ($missing.Count -gt 0) { say ('Not installed for this account (left alone): ' + ($missing -join ', ') + '.') }
  checkFrameworks @('Microsoft.VCLibs.140.00', 'Microsoft.UI.Xaml.2.8', 'Microsoft.WindowsAppRuntime') ($installed -gt 0)
  if ($script:wrong -eq 0 -and -not (verifying)) {
    next 'Tick the app that will not open and run this fix again.'
  }
}
