# Checks File Explorer crashes and hangs with faulting modules, non-Microsoft shell extensions and icon overlays (15-slot limit), unreachable mapped network drives, and Quick Access store health. Nothing is changed.
#use apps-inspect, net
if (verifying) { Microsoft.PowerShell.Utility\Start-Sleep -Seconds 3 }
$explorer = @(Microsoft.PowerShell.Management\Get-Process -Name explorer -ErrorAction SilentlyContinue)
if ($explorer.Count -eq 0) {
  problem 'File Explorer is not running.'
  next 'Press Ctrl+Shift+Esc to open Task Manager, choose Run new task, type explorer.exe and press Enter.'
} else {
  good 'File Explorer is running.'
}

$span = period 7
$crashes = @(crashDetails @('explorer.exe') 7)
$hangs = @(hangDetails @('explorer.exe') 7)
$culpritDlls = @()
if ($crashes.Count -gt 0) {
  $mods = summarizeModules $crashes
  say ("explorer.exe crashed $($crashes.Count) times $span" + $(if ($mods) { " (faulting modules: $mods)" } else { '' }) + '.')
  foreach ($c in $crashes) { if ($c.Module -and $c.Module -notmatch '^(explorer\.exe|ntdll\.dll|kernelbase\.dll|ucrtbase\.dll|combase\.dll|shell32\.dll|windows\.storage\.dll|twinui\.pcshell\.dll|msvcrt\.dll|unknown)$') { $culpritDlls += $c.Module } }
  if ($crashes.Count -ge 2 -or (verifying)) { problem "File Explorer crashed $($crashes.Count) times $span." }
  else { maybe "File Explorer crashed once $span." }
}
if ($hangs.Count -gt 0) {
  say "explorer.exe hung $($hangs.Count) times $span."
  if ($hangs.Count -ge 2 -or (verifying)) { problem "File Explorer froze (stopped responding) $($hangs.Count) times $span." }
  else { maybe "File Explorer froze once $span." }
}
if ($crashes.Count -eq 0 -and $hangs.Count -eq 0) { good "No File Explorer crashes or freezes were recorded $span." }

# Inspect non-Microsoft context menu handlers and icon overlays by product, without modifying anything.
$sysRoot = [Environment]::GetFolderPath('Windows')
$thirdParty = @{}; $dllToProduct = @{}
function inspectClsid([string]$clsid) {
  if (-not $clsid -or $clsid -notmatch '^\{[0-9A-Fa-f\-]+\}$') { return $null }
  foreach ($base in "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\InprocServer32", "Registry::HKEY_CLASSES_ROOT\WOW6432Node\CLSID\$clsid\InprocServer32") {
    $k = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $base -ErrorAction SilentlyContinue
    if (-not $k) { continue }
    $raw = [string]$k.'(default)'
    if (-not $raw) { continue }
    $dll = [Environment]::ExpandEnvironmentVariables($raw.Trim('"'))
    if (-not [IO.File]::Exists($dll)) { continue }
    if ($dll.StartsWith("$sysRoot\System32\", [StringComparison]::OrdinalIgnoreCase) -or $dll.StartsWith("$sysRoot\SysWOW64\", [StringComparison]::OrdinalIgnoreCase) -or $dll.StartsWith("$sysRoot\SystemApps\", [StringComparison]::OrdinalIgnoreCase)) { return $null }
    try {
      $vi = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll)
      if ($vi.CompanyName -and $vi.CompanyName -like '*Microsoft*') { return $null }
      $prod = if ($vi.ProductName) { $vi.ProductName.Trim() } elseif ($vi.CompanyName) { $vi.CompanyName.Trim() } else { [IO.Path]::GetFileName($dll) }
      $leaf = [IO.Path]::GetFileName($dll)
      $dllToProduct[$leaf.ToLowerInvariant()] = $prod
      return [pscustomobject]@{ Product = $prod; Dll = $leaf }
    } catch { return $null }
  }
  return $null
}

$ctxRoots = @(
  'Registry::HKEY_CLASSES_ROOT\*\shellex\ContextMenuHandlers',
  'Registry::HKEY_CLASSES_ROOT\Directory\shellex\ContextMenuHandlers',
  'Registry::HKEY_CLASSES_ROOT\Folder\shellex\ContextMenuHandlers',
  'Registry::HKEY_CLASSES_ROOT\Directory\Background\shellex\ContextMenuHandlers'
)
foreach ($root in $ctxRoots) {
  foreach ($sub in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
    $val = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $sub.PSPath -ErrorAction SilentlyContinue).'(default)'
    $clsid = if ($sub.PSChildName -match '^\{') { $sub.PSChildName } else { $val }
    $hit = inspectClsid $clsid
    if ($hit) { $thirdParty[$hit.Product] = 'context menu' }
  }
}

$overlayRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers'
$overlays = @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $overlayRoot -ErrorAction SilentlyContinue)
$overlayProds = @()
foreach ($ov in $overlays) {
  $clsid = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $ov.PSPath -ErrorAction SilentlyContinue).'(default)'
  $hit = inspectClsid $clsid
  if ($hit) { $thirdParty[$hit.Product] = 'icon overlay'; $overlayProds += $hit.Product }
}
if ($overlays.Count -gt 15) {
  $list = ($overlayProds | Microsoft.PowerShell.Utility\Select-Object -Unique | Microsoft.PowerShell.Utility\Select-Object -First 6) -join ', '
  say "ShellIconOverlayIdentifiers count: $($overlays.Count) (products: $list)."
  maybe "More than 15 icon overlays are installed ($($overlays.Count)); Windows only uses the first 15, and extra overlays from $list can slow Explorer down."
} else {
  say "Icon overlay handlers: $($overlays.Count) of 15 slots used."
}

if ($culpritDlls.Count -gt 0) {
  $uniq = @($culpritDlls | Microsoft.PowerShell.Utility\Select-Object -Unique)
  $prods = @($uniq | Microsoft.PowerShell.Core\ForEach-Object { $p = $dllToProduct[$_.ToLowerInvariant()]; if ($p) { $p } else { $_ } } | Microsoft.PowerShell.Utility\Select-Object -Unique)
  say ('Third-party modules seen in Explorer crashes: ' + ($uniq -join ', ') + '.')
  next ('Update or turn off the third-party shell extension involved in File Explorer crashes: ' + ($prods -join ', ') + '.')
} elseif ($thirdParty.Count -gt 0) {
  $prods = @($thirdParty.Keys | Microsoft.PowerShell.Utility\Sort-Object | Microsoft.PowerShell.Utility\Select-Object -First 8)
  say ('Non-Microsoft shell extensions installed: ' + ($prods -join ', ') + '.')
  if ($crashes.Count -gt 0 -or $hangs.Count -gt 0) {
    next ('If right-click menus or folders stay slow, try updating or turning off shell extensions from: ' + ($prods -join ', ') + '.')
  }
} else {
  say 'No third-party context menu or icon overlay shell extensions were found.'
}

# Dead mapped network drives (non-blocking): normal on a laptop away from home (maybe), problem only when Explorer also hung.
$deadDrives = @()
foreach ($m in @(SmbShare\Get-SmbMapping -ErrorAction SilentlyContinue)) {
  if ("$($m.Status)" -eq 'Unavailable') { $deadDrives += "$($m.LocalPath) -> $($m.RemotePath)" }
}
if (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKCU:\Network') {
  foreach ($k in @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath 'HKCU:\Network' -ErrorAction SilentlyContinue)) {
    $rp = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $k.PSPath -ErrorAction SilentlyContinue).RemotePath
    if ($rp -match '^\\\\([^\\]+)\\') {
      $srv = $Matches[1]
      $label = "$($k.PSChildName): -> $rp"
      if ($deadDrives -notcontains $label -and -not (tcpAnswers $srv 445 700)) { $deadDrives += $label }
    }
  }
}
if ($deadDrives.Count -gt 0) {
  say ('Unreachable mapped network drives: ' + ($deadDrives -join '; ') + '.')
  if ($hangs.Count -gt 0) {
    problem 'A mapped network drive cannot be reached while File Explorer has been freezing.'
    next 'Run Disconnect stuck network folders, or remove dead network drives in File Explorer.'
  } else {
    maybe 'A mapped network drive cannot be reached right now (normal if you are away from that network; disconnect it if folders hang).'
  }
} else {
  say 'No unreachable mapped network drives were found.'
}

# Quick Access and Jump List store health: 0-byte Quick Access database is damaged; large stores are only noted as maybe.
$ad = [IO.Path]::Combine($env:APPDATA, 'Microsoft\Windows\Recent\AutomaticDestinations')
if ([IO.Directory]::Exists($ad)) {
  $files = @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $ad -File -ErrorAction SilentlyContinue)
  $sum = if ($files.Count -gt 0) { ($files | Microsoft.PowerShell.Utility\Measure-Object -Property Length -Sum).Sum } else { 0 }
  $mb = [math]::Round($sum / 1MB, 2)
  say "Quick Access and Jump Lists store ($ad): $($files.Count) files, $mb MB."
  $qaFile = [IO.Path]::Combine($ad, 'f01b4d95cf55d32a.automaticDestinations-ms')
  if ([IO.File]::Exists($qaFile) -and ([IO.FileInfo]::new($qaFile)).Length -eq 0) {
    say 'Quick Access file f01b4d95cf55d32a.automaticDestinations-ms is 0 bytes.'
    problem 'The Quick Access database file is empty (0 bytes) and damaged.' 'clear-recent'
  } elseif ($sum -gt 30MB -or $files.Count -gt 500) {
    maybe "The Quick Access and Jump Lists folder is large ($($files.Count) files, $mb MB); clearing it may help if File Explorer is slow." 'clear-recent'
  } else {
    good 'Quick Access and Jump Lists look healthy.'
  }
}
finish
