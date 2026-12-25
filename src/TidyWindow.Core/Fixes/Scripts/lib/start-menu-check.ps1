#use apps-inspect
# Shared shell package list and read-only health check for Fix Start menu and taskbar.
# Microsoft.UI.Xaml.CBS comes first: ShellExperienceHost, StartMenuExperienceHost and Settings depend on it.
function shellPackages {
  $apps = "$env:SystemRoot\SystemApps"
  @(
    @{ Name = 'Microsoft.UI.Xaml.CBS'; Folder = "$apps\Microsoft.UI.Xaml.CBS_8wekyb3d8bbwe"; Core = $false },
    @{ Name = 'MicrosoftWindows.Client.Core'; Folder = "$apps\MicrosoftWindows.Client.Core_cw5n1h2txyewy"; Core = $false },
    @{ Name = 'MicrosoftWindows.Client.CBS'; Folder = "$apps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy"; Core = $false },
    @{ Name = 'Microsoft.Windows.ShellExperienceHost'; Folder = "$apps\ShellExperienceHost_cw5n1h2txyewy"; Core = $true },
    @{ Name = 'Microsoft.Windows.StartMenuExperienceHost'; Folder = "$apps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy"; Core = $true },
    @{ Name = 'windows.immersivecontrolpanel'; Folder = "$env:SystemRoot\ImmersiveControlPanel"; Core = $true }
  )
}
function shellPackageIssues {
  $missing = @(); $damaged = @()
  foreach ($item in (shellPackages)) {
    $pkg = app $item.Name
    if (-not $pkg) {
      $copy = Microsoft.PowerShell.Management\Join-Path $item.Folder 'AppXManifest.xml'
      if ($item.Core -or [IO.File]::Exists($copy)) { $missing += $item.Name }
      continue
    }
    $why = appProblem $pkg
    if ($why) { $damaged += "$($item.Name) ($why)" }
  }
  return [pscustomobject]@{ Missing = $missing; Damaged = $damaged }
}
function checkStartMenu {
  if (verifying) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 3 }
  $issues = shellPackageIssues
  if ($issues.Missing.Count -gt 0) {
    say ('Missing shell packages for this account: ' + ($issues.Missing -join ', ') + '.')
    problem 'Part of the Start menu or taskbar is not registered for your account.'
  }
  if ($issues.Damaged.Count -gt 0) {
    say ('Damaged shell packages: ' + ($issues.Damaged -join ', ') + '.')
    problem 'Part of the Start menu or taskbar is damaged.'
  }
  if ($issues.Missing.Count -eq 0 -and $issues.Damaged.Count -eq 0) {
    good 'The Start menu, taskbar, search and Settings apps are all registered and healthy.'
  }

  $explorer = @(Microsoft.PowerShell.Management\Get-Process -Name explorer -ErrorAction SilentlyContinue)
  if ($explorer.Count -eq 0) { problem 'File Explorer (the taskbar and desktop) is not running.' }
  else { good 'File Explorer is running.' }

  checkService 'StateRepository'
  checkService 'TextInputManagementService'
  checkOnDemandService 'AppXSvc'

  $patchers = @()
  if ((Microsoft.PowerShell.Management\Test-Path -LiteralPath "$env:ProgramFiles\ExplorerPatcher") -or (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKCU:\Software\ExplorerPatcher')) { $patchers += 'ExplorerPatcher' }
  if ((Microsoft.PowerShell.Management\Test-Path -LiteralPath "$env:ProgramFiles\StartAllBack") -or (Microsoft.PowerShell.Management\Test-Path -LiteralPath "$env:LOCALAPPDATA\StartAllBack") -or (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKCU:\Software\StartAllBack')) { $patchers += 'StartAllBack' }
  if ((Microsoft.PowerShell.Management\Test-Path -LiteralPath "$env:ProgramFiles\Stardock\Start11") -or (Microsoft.PowerShell.Management\Test-Path -LiteralPath "${env:ProgramFiles(x86)}\Stardock\Start11") -or (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKCU:\Software\Stardock\Start8\Start8.ini\Start8')) { $patchers += 'Start11' }
  if ($patchers.Count -gt 0) {
    maybe ('A third-party taskbar or Start menu tool is installed (' + ($patchers -join ', ') + '). These tools often break after a Windows update; update or turn it off temporarily if problems remain.')
  }

  $shellExes = @('StartMenuExperienceHost.exe', 'ShellExperienceHost.exe', 'SearchHost.exe', 'SearchApp.exe', 'explorer.exe', 'SystemSettings.exe')
  $crashed = @(crashDetails $shellExes 7)
  $span = period 7
  if ($crashed.Count -gt 0) {
    $byApp = @($crashed | Microsoft.PowerShell.Utility\Group-Object App | Microsoft.PowerShell.Utility\Sort-Object Count -Descending)
    $summary = ($byApp | Microsoft.PowerShell.Core\ForEach-Object { "$($_.Name) ($($_.Count))" }) -join ', '
    $mods = summarizeModules $crashed
    say ("Shell crash log ($span): $summary" + $(if ($mods) { "; faulting modules: $mods" } else { '' }) + '.')
    if ($crashed.Count -ge 2 -or (verifying)) {
      problem "The Start menu, taskbar or search crashed $($crashed.Count) times $span."
    } else {
      maybe "The Start menu, taskbar or search crashed once $span."
    }
  } else {
    good "No Start menu, taskbar or search crashes were recorded $span."
  }
}
