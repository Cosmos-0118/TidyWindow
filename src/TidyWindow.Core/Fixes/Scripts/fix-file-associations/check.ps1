# Checks .exe and .lnk handlers against Windows defaults and checks common file types and web links for defaults pointing to uninstalled apps or missing programs. Nothing is changed.
#use say
function readChoice([string]$basePath) {
  $latest = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$basePath\UserChoiceLatest\ProgId" -ErrorAction SilentlyContinue
  if ($latest -and $latest.ProgId) { return [string]$latest.ProgId }
  $uc = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$basePath\UserChoice" -ErrorAction SilentlyContinue
  if ($uc -and $uc.ProgId) { return [string]$uc.ProgId }
  return ''
}

function extractExe([string]$command) {
  if (-not $command) { return '' }
  $c = [Environment]::ExpandEnvironmentVariables($command.Trim())
  if ($c.StartsWith('"')) {
    $end = $c.IndexOf('"', 1)
    if ($end -gt 1) { return $c.Substring(1, $end - 1) }
  }
  $parts = $c -split '\s+'
  if ($parts.Count -gt 0) { return $parts[0] }
  return ''
}

function friendlyApp([string]$progId) {
  switch -Wildcard ($progId) {
    'MSEdge*' { return 'Microsoft Edge' }
    'ChromeHTML*' { return 'Google Chrome' }
    'Firefox*' { return 'Firefox' }
    'BraveHTML*' { return 'Brave' }
    'VLC.*' { return 'VLC' }
    'AcroExch*' { return 'Adobe Acrobat' }
    'AppXqj98qxeaynz6dv4459ayz6bnqxbyaqcs' { return 'Media Player' }
    default { return '' }
  }
}

function joinList([string[]]$items) {
  if ($items.Count -eq 0) { return '' }
  if ($items.Count -eq 1) { return $items[0] }
  if ($items.Count -eq 2) { return "$($items[0]) and $($items[1])" }
  return (($items[0..($items.Count - 2)] -join ', ') + ' and ' + $items[-1])
}

# 1. Critical .exe and .lnk handlers must match Windows defaults.
$exeChoice = readChoice 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.exe'
$exeClass = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'Registry::HKEY_CLASSES_ROOT\.exe' -ErrorAction SilentlyContinue).'(default)'
$exeCmd = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'Registry::HKEY_CLASSES_ROOT\exefile\shell\open\command' -ErrorAction SilentlyContinue).'(default)'
if ($exeChoice -and $exeChoice -ne 'exefile') {
  say ".exe UserChoice ProgId is $exeChoice (expected none or exefile)."
  problem 'Program files (.exe) are set to open with something other than Windows.'
} elseif ($exeClass -and $exeClass -ne 'exefile') {
  say "HKCR\.exe default is $exeClass (expected exefile)."
  problem 'Program files (.exe) are not associated with Windows normally.'
} elseif ($exeCmd -and $exeCmd -notlike '*%1*') {
  say "HKCR\exefile\shell\open\command is: $exeCmd"
  problem 'The command Windows uses to launch .exe programs looks altered.'
} else {
  good 'Program files (.exe) use the Windows default.'
}

$lnkChoice = readChoice 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.lnk'
$lnkClass = [string](Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'Registry::HKEY_CLASSES_ROOT\.lnk' -ErrorAction SilentlyContinue).'(default)'
if ($lnkChoice -and $lnkChoice -ne 'lnkfile') {
  say ".lnk UserChoice ProgId is $lnkChoice (expected none or lnkfile)."
  problem 'Desktop and Start menu shortcuts (.lnk) are overridden and may open in the wrong app.'
} elseif ($lnkClass -and $lnkClass -ne 'lnkfile') {
  say "HKCR\.lnk default is $lnkClass (expected lnkfile)."
  problem 'Shortcuts (.lnk) are not associated with Windows normally.'
} else {
  good 'Shortcuts (.lnk) use the Windows default.'
}

# 2. Common web links and file types: check whether defaults point to a missing app or gone executable.
$targets = @(
  @{ Label = 'http links'; Path = 'HKCU:\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http' },
  @{ Label = 'https links'; Path = 'HKCU:\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https' }
)
foreach ($ext in '.html', '.pdf', '.txt', '.jpg', '.png', '.mp4', '.mp3', '.zip', '.docx', '.xlsx') {
  $targets += @{ Label = $ext; Path = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$ext" }
}

$checked = 0; $brokenTypes = @(); $namedApps = @()
foreach ($t in $targets) {
  $progId = readChoice $t.Path
  if (-not $progId) { continue }
  $checked++
  $root = $null
  foreach ($cand in "HKCU:\Software\Classes\$progId", "HKLM:\SOFTWARE\Classes\$progId") {
    if (Microsoft.PowerShell.Management\Test-Path -LiteralPath $cand) { $root = $cand; break }
  }
  if (-not $root) {
    $friendly = friendlyApp $progId
    $note = if ($friendly) { "$friendly ($progId)" } else { $progId }
    say "$($t.Label) points to $note, which is no longer installed or registered."
    $brokenTypes += $t.Label
    if ($friendly -and $namedApps -notcontains $friendly) { $namedApps += $friendly }
    continue
  }
  $openKey = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$root\shell\open\command" -ErrorAction SilentlyContinue
  if ($openKey -and -not $openKey.DelegateExecute -and $openKey.'(default)') {
    $exe = extractExe ([string]$openKey.'(default)')
    if ($exe -and [IO.Path]::IsPathRooted($exe) -and -not [IO.File]::Exists($exe)) {
      say "$($t.Label) ($progId) points to $exe, which is missing on disk."
      $brokenTypes += $t.Label
      $friendly = friendlyApp $progId
      if ($friendly -and $namedApps -notcontains $friendly) { $namedApps += $friendly }
    }
  }
}

if ($brokenTypes.Count -eq 0) {
  good "All $checked checked file types and web links point to installed apps."
} else {
  $typesText = joinList $brokenTypes
  $appsHint = if ($namedApps.Count -gt 0) { ' (' + (joinList $namedApps) + ')' } else { '' }
  $verb = if ($brokenTypes.Count -eq 1) { 'opens' } else { 'open' }
  problem "$typesText $verb with apps that are no longer installed$appsHint."
  next 'Open Settings > Apps > Default apps, search for those file types or links, and pick an installed app (or choose Reset all default apps at the bottom).'
}
finish
