#use say, events, restart
# Windows Update failures from the System log, and what their error codes mean (Microsoft's Windows Update, servicing and upgrade lists).
function hexCode($value) { if ("$value" -match '^0x([0-9a-fA-F]{1,8})$') { '0x' + $matches[1].ToUpperInvariant().PadLeft(8, '0') } else { '0x{0:X8}' -f [int]$value } }
# Kind says who can deal with it: store, database, reset, network, space, restart, disabled, recovery, installers, access, inuse or unknown.
function updateError([string]$code) {
  $kind = 'unknown'; $why = 'an error Microsoft''s lists here do not explain'
  switch ($code) {
    '0x80073712' { $kind = 'store'; $why = 'the component store (what Windows repairs itself from) is damaged' }
    '0x800F081F' { $kind = 'store'; $why = 'files it needs are missing from the component store' }
    '0x800F0831' { $kind = 'store'; $why = 'the component store is damaged' }
    '0x800F0825' { $kind = 'store'; $why = 'a partly installed component blocks it' }
    '0x80073701' { $kind = 'store'; $why = 'a component it depends on is missing' }
    '0x8007371B' { $kind = 'store'; $why = 'a component it depends on is missing' }
    '0x800736CC' { $kind = 'store'; $why = 'a component file does not match what Windows expects' }
    '0x80070570' { $kind = 'store'; $why = 'a file is corrupted and unreadable' }
    '0x800F0984' { $kind = 'store'; $why = 'a component file it builds on is missing' }
    '0x800F0986' { $kind = 'store'; $why = 'a component file could not be rebuilt' }
    '0x800F0982' { $kind = 'store'; $why = 'a matching component could not be found' }
    '0x80248007' { $kind = 'database'; $why = 'the update database is missing information' }
    '0x80248002' { $kind = 'database'; $why = 'the update database is in a bad state' }
    '0x80248014' { $kind = 'database'; $why = 'the update database does not know the update service' }
    '0x80070002' { $kind = 'database'; $why = 'a file the update needs was not found' }
    '0x80070003' { $kind = 'database'; $why = 'a folder the update needs was not found' }
    '0x800B0100' { $kind = 'database'; $why = 'a downloaded file has no signature' }
    '0x800B0109' { $kind = 'database'; $why = 'a signature does not lead to a trusted certificate' }
    '0x80096004' { $kind = 'database'; $why = 'a signature could not be verified' }
    '0x800B0101' { $kind = 'clock'; $why = 'a certificate is not valid at the time this PC shows' }
    '0x80242006' { $kind = 'reset'; $why = 'the update information is not valid' }
    '0x8007000D' { $kind = 'reset'; $why = 'the downloaded data is damaged' }
    '0x80240034' { $kind = 'reset'; $why = 'the download failed' }
    '0x8024200D' { $kind = 'reset'; $why = 'it has to be downloaded again' }
    '0x80240022' { $kind = 'reset'; $why = 'every update in the batch failed, often because an antivirus blocks the update folder' }
    '0x80240FFF' { $kind = 'reset'; $why = 'an unexpected error inside Windows Update' }
    '0x80072EE2' { $kind = 'network'; $why = 'the connection to the update servers timed out' }
    '0x80072EFD' { $kind = 'network'; $why = 'the update servers could not be reached' }
    '0x80072EFE' { $kind = 'network'; $why = 'the connection to the update servers was cut off' }
    '0x80D02002' { $kind = 'network'; $why = 'the download timed out' }
    '0x8024402C' { $kind = 'network'; $why = 'the server or proxy name could not be looked up' }
    '0x8024401C' { $kind = 'network'; $why = 'the server timed out waiting' }
    '0x8024401B' { $kind = 'network'; $why = 'a proxy asks for a sign-in' }
    '0x80244022' { $kind = 'network'; $why = 'the update server was too busy' }
    '0x80244018' { $kind = 'network'; $why = 'the server or a proxy refused the request' }
    '0x80244019' { $kind = 'network'; $why = 'the file was not found on the server' }
    '0x80072F8F' { $kind = 'clock'; $why = 'the secure connection failed, often because the clock is wrong' }
    '0x80070070' { $kind = 'space'; $why = 'there is not enough free space' }
    '0x80070BC9' { $kind = 'restart'; $why = 'a restart is needed to finish an earlier change' }
    '0x80240016' { $kind = 'restart'; $why = 'another installation was running or a restart was pending' }
    '0x80242014' { $kind = 'restart'; $why = 'it is still waiting for a restart to finish' }
    '0x80070422' { $kind = 'disabled'; $why = 'a service it needs is turned off' }
    '0x8024002E' { $kind = 'disabled'; $why = 'access to Windows Update is blocked on this PC' }
    '0x80070643' { $kind = 'recovery'; $why = 'an installer inside the update failed' }
    '0x800F0922' { $kind = 'installers'; $why = 'an install step failed: no connection to the servers, or the small System Reserved partition is full' }
    '0x80070005' { $kind = 'access'; $why = 'Windows was denied access to a file or setting' }
    '0x80070020' { $kind = 'access'; $why = 'another program, often an antivirus, holds a file open' }
    '0x80073D02' { $kind = 'inuse'; $why = 'the app was open while it was being updated' }
  }
  [pscustomobject]@{ Kind = $kind; Why = $why }
}
# The one thing to do about a failed update of this kind.
function updateNext([string]$kind, [string]$title = '') {
  switch ($kind) {
    'store' { 'Run Repair Windows system files, then check for updates again.' }
    'database' { 'Run Fix Windows Update, then check for updates again.' }
    'reset' { 'Run Fix Windows Update, then check for updates again.' }
    'network' { 'Check the internet connection, turn off any VPN or proxy, and check for updates again.' }
    'clock' { 'Run Fix the clock, then check for updates again.' }
    'space' { 'Free space on the system drive (the Cleanup page shows what is safe to remove), then check for updates again.' }
    'restart' { 'Restart Windows, then check for updates again.' }
    'disabled' { 'Run Fix Windows Update with Turn the update services on ticked.' }
    'recovery' { if ($title -match 'KB5034441|KB5034440|WinRE|Recovery|Safe OS') { 'The Windows recovery partition is too small for this update. Microsoft article KB5028997 gives the steps to give it 250 MB more; back up first.' } else { 'Run Fix programs that will not install or uninstall, restart, and check for updates again. If this is a recovery (WinRE) update, Microsoft article KB5028997 applies.' } }
    'installers' { 'Disconnect any VPN and check for updates again. If it still fails, the System Reserved (or EFI) partition is likely full.' }
    'access' { 'Restart Windows and check for updates again. If it fails again, run Repair Windows system files.' }
    'inuse' { 'Close the app named in the update, then check for updates again.' }
    default { 'Run Fix Windows Update. If it fails again, search Microsoft support for the error code.' }
  }
}
# Updates that failed in the last days and have not installed since, newest first. Defender's daily definitions are left out: the next one
# replaces a failed one. Wrap the call in @( ).
function failedUpdates([int]$days = 30) {
  $done = @{}; $failed = [ordered]@{}
  foreach ($entry in @(recent 'System' 'Microsoft-Windows-WindowsUpdateClient' @(19, 20) $days 600)) {
    $title = "$(eventValue $entry 'updateTitle')"
    if (-not $title -or $title -match 'KB2267602|KB2461484|KB4052623|KB915597') { continue }
    $key = $title; if ($title -match 'KB\d{6,8}') { $key = $matches[0] }
    # The same update a month later has another number and date: what is left of the title is the same.
    $stem = ($title -replace '\([^)]*\)', '' -replace 'KB\d+', '' -replace '[\d\.\-]+', '' -replace '\s+', ' ').Trim()
    if ($entry.Id -eq 19) { $done[$key] = $true; $done["~$stem"] = $true; continue }
    if ($done[$key] -or $done["~$stem"]) { continue }
    if ($failed.Contains($key)) { $failed[$key].Count++ }
    else { $failed[$key] = [pscustomobject]@{ Title = $title; Name = (shortTitle $title); Code = (hexCode (eventValue $entry 'errorCode')); Count = 1; Last = $entry.TimeCreated; Store = [bool]($title -match '^9[A-Z0-9]{11}-') } }
  }
  $failed.Values
}
function shortTitle([string]$title) { $t = $title -replace ' - Current Channel.*$', '' -replace '^9[A-Z0-9]{11}-', ''; if ($t.Length -gt 90) { $t.Substring(0, 87) + '...' } else { $t } }
# What keeps updates from arriving at all: a company server or a setting that blocks them, a pause, little free space or a pending restart.
function updateBlockers {
  $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
  $p = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath $policy -ErrorAction SilentlyContinue
  $au = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath "$policy\AU" -ErrorAction SilentlyContinue
  if ($p.DisableWindowsUpdateAccess -eq 1) { maybe 'A policy blocks access to Windows Update (DisableWindowsUpdateAccess). A tool that turns updates off may have set it.'; next 'If you did not mean to block updates, undo that tool or policy.' }
  if ($p.DoNotConnectToWindowsUpdateInternetLocations -eq 1) { maybe 'A policy stops this PC from using Microsoft''s update servers.' }
  if ($p.WUServer -and $au.UseWUServer -eq 1) { maybe ('Updates come from a company server, ' + $p.WUServer + ', not from Microsoft.'); next 'If this is not a work PC, a tool left that policy behind and it has to be removed.' }
  if ($au.NoAutoUpdate -eq 1) { maybe 'A policy turns automatic updates off (NoAutoUpdate).' }
  $pause = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings' -ErrorAction SilentlyContinue).PauseUpdatesExpiryTime
  if ($pause) { $until = [DateTime]::MinValue; if ([DateTime]::TryParse($pause, [ref]$until) -and $until -gt [DateTime]::Now) { maybe ('Updates are paused until ' + $until.ToString('d') + '.'); next 'Resume them in Settings > Windows Update.' } }
  $free = ([IO.DriveInfo]::new($env:SystemDrive)).AvailableFreeSpace
  if ($free -lt 4GB) { problem ('Only ' + [Math]::Round($free / 1GB, 1) + ' GB is free on ' + $env:SystemDrive + ', which is too little to install updates.'); next (updateNext 'space') }
  elseif ($free -lt 10GB) { maybe ([string][Math]::Round($free / 1GB, 1) + ' GB is free on ' + $env:SystemDrive + '. A large update may not fit.') }
  $why = pendingRestart
  if ($why) { maybe ('Windows says ' + $why + '.'); next 'Restart Windows before anything else.' }
}
# Whether an error about the update database happened before the database was last made, so it has been dealt with already.
function beforeTheDatabase($when) {
  $file = [IO.Path]::Combine($env:SystemRoot, 'SoftwareDistribution\DataStore\DataStore.edb')
  [IO.File]::Exists($file) -and $when -lt [IO.File]::GetCreationTime($file)
}
