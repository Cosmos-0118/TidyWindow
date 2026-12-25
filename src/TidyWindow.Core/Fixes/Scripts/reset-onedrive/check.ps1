# Checks OneDrive installation, version, running state, signed-in accounts, Files On-Demand, disk space, Group Policy blocks and recent crashes. Nothing is changed.
#use apps-inspect
$exe = @("$env:LOCALAPPDATA\Microsoft\OneDrive\OneDrive.exe", "$env:ProgramFiles\Microsoft OneDrive\OneDrive.exe", "${env:ProgramFiles(x86)}\Microsoft OneDrive\OneDrive.exe") | Microsoft.PowerShell.Core\Where-Object { [IO.File]::Exists($_) } | Microsoft.PowerShell.Utility\Select-Object -First 1
if (-not $exe -and @(Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue).Count -eq 0) {
  say 'OneDrive is not installed on this PC.'
  exit 0
}
if ($exe) {
  $ver = ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe)).ProductVersion
  say "OneDrive is installed ($ver) at $exe."
}
if (verifying) {
  $limit = [DateTime]::UtcNow.AddSeconds(10)
  while (-not (Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $limit) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 1 }
}
$proc = @(Microsoft.PowerShell.Management\Get-Process -Name OneDrive -ErrorAction SilentlyContinue)

$blocked = $false
foreach ($polPath in 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OneDrive', 'HKCU:\Software\Policies\Microsoft\Windows\OneDrive') {
  $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $polPath -ErrorAction SilentlyContinue
  if ($p -and ($p.DisableFileSyncNGSC -eq 1 -or $p.DisableFileSync -eq 1)) {
    say "Policy $polPath blocks OneDrive sync (DisableFileSyncNGSC / DisableFileSync = 1)."
    $blocked = $true
  }
}

$accounts = @()
$acctRoot = 'HKCU:\Software\Microsoft\OneDrive\Accounts'
if (Microsoft.PowerShell.Management\Test-Path -LiteralPath $acctRoot) {
  foreach ($key in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $acctRoot -ErrorAction SilentlyContinue)) {
    $props = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
    if ($props -and $props.UserFolder) {
      $accounts += [pscustomobject]@{ Name = $key.PSChildName; Folder = [string]$props.UserFolder }
    }
  }
}

if ($blocked) {
  if ($accounts.Count -gt 0) {
    problem 'OneDrive is blocked by a Windows policy on this PC.'
    next 'Ask your administrator or clear the OneDrive policy; restarting or resetting OneDrive cannot override it.'
  } else {
    maybe 'OneDrive is disabled by a Windows policy, and no account is signed in.'
  }
}

$odSettings = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\OneDrive' -ErrorAction SilentlyContinue
if ($odSettings -and $null -ne $odSettings.FilesOnDemandEnabled) {
  $fod = if ($odSettings.FilesOnDemandEnabled -eq 1) { 'on' } else { 'off' }
  say "Files On-Demand is $fod."
}

if ($accounts.Count -eq 0) {
  say 'No OneDrive account is signed in for this user.'
} else {
  say ('Signed-in OneDrive accounts: ' + (($accounts | Microsoft.PowerShell.Core\ForEach-Object { $_.Name }) -join ', ') + '.')
  $checkedDrives = @{}
  foreach ($a in $accounts) {
    $root = [IO.Path]::GetPathRoot($a.Folder)
    if ($root -and -not $checkedDrives[$root]) {
      $checkedDrives[$root] = $true
      try {
        $drv = [IO.DriveInfo]::new($root)
        if ($drv.IsReady) {
          $freeGb = [math]::Round($drv.AvailableFreeSpace / 1GB, 2)
          if ($drv.AvailableFreeSpace -lt 1GB) {
            say "Drive $root ($($a.Folder)) has only $freeGb GB free."
            problem "Drive $root is nearly full ($freeGb GB free), which stops OneDrive from syncing."
            next "Free up space on drive $root so OneDrive can sync."
          } else {
            say "Drive $root has $freeGb GB free."
          }
        }
      } catch { }
    }
  }
}

if ($proc.Count -gt 0) {
  good 'OneDrive is running.'
} elseif ($accounts.Count -gt 0 -and -not $blocked) {
  blocked 'OneDrive is signed in but not running, so nothing is synced.'
} else {
  say 'OneDrive is not running.'
}

$span = period 7
$crashed = @(crashDetails @('OneDrive.exe', 'OneDriveStandaloneUpdater.exe') 7)
if ($crashed.Count -gt 0) {
  $mods = summarizeModules $crashed
  say ("OneDrive crashed $($crashed.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  if ($crashed.Count -ge 2 -or (verifying)) {
    problem "OneDrive crashed $($crashed.Count) times $span."
    if (verifying) { next 'Download and run the latest OneDrive installer from Microsoft if it keeps crashing.' }
  } else {
    maybe "OneDrive crashed once $span."
  }
}
finish
