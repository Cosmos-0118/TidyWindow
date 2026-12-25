#use say
# What System File Checker and DISM last recorded in CBS.log. SFC writes [SR] lines, for up to 100 files at a time; DISM writes a
# summary with "Operation result". Only the end of the log is read, sharing it with the servicing service that writes it.
function cbsText {
  $file = "$env:SystemRoot\Logs\CBS\CBS.log"
  if (-not [IO.File]::Exists($file)) { return '' }
  $stream = [IO.File]::Open($file, 'Open', 'Read', 'ReadWrite')
  try { $null = $stream.Seek(-[Math]::Min($stream.Length, 32MB), 'End'); [IO.StreamReader]::new($stream).ReadToEnd() } finally { $stream.Dispose() }
}
function logTime([string]$text) { [DateTime]::ParseExact($text, 'yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture) }
# The newest scan of all system files (not the check of a single file Windows does by itself): when it ended, the files it could not repair.
function lastScan([string]$text) {
  $newest = $null; $run = $null; $previous = [DateTime]::MinValue; $closed = $false
  foreach ($line in [regex]::Matches($text, '(?m)^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d),[^\r\n]*?\[SR\] ([^\r\n]*)')) {
    $time = logTime $line.Groups[1].Value; $said = $line.Groups[2].Value
    $batch = 0; if ($said -match '^Verifying (\d+) ') { $batch = [int]$matches[1] }
    # A new run starts after a pause, or with the first group after the last, smaller group of the run before.
    if (-not $run -or ($time - $previous).TotalMinutes -gt 3 -or ($closed -and $batch -gt 0)) { $run = [pscustomobject]@{ Time = $time; Full = $false; Cannot = @{}; Repaired = 0 }; $closed = $false }
    if ($batch -gt 0) { if ($batch -eq 100) { $run.Full = $true }; $closed = $batch -lt 100 }
    if ($said -match '^Cannot repair member file') { $name = $said; if ($said -match '\[l:[^\]]*\]\W*([^\\"'' ]+\.\w+)') { $name = $matches[1] }; $run.Cannot[$name] = $true }
    elseif ($said -match '^Repairing corrupted file') { $run.Repaired++ }
    $previous = $time; $run.Time = $time
    if ($run.Full) { $newest = $run }
  }
  $newest
}
# The newest DISM repair of the component store: when, its result code and how much damage it found and repaired.
function lastRepair([string]$text) {
  $all = [regex]::Matches($text, 'Operation result:\s*(0x[0-9a-fA-F]+)')
  if ($all.Count -eq 0) { return }
  $last = $all[$all.Count - 1]
  $stamp = [regex]::new('\d{4}-\d\d-\d\d \d\d:\d\d:\d\d', [Text.RegularExpressions.RegexOptions]::RightToLeft).Match($text, $last.Index)
  if (-not $stamp.Success) { return }
  $after = $text.Substring($last.Index, [Math]::Min(6000, $text.Length - $last.Index))
  $detected = 0; if ($after -match 'Total Detected Corruption:\s*(\d+)') { $detected = [int]$matches[1] }
  $repaired = 0; if ($after -match 'Total Repaired Corruption:\s*(\d+)') { $repaired = [int]$matches[1] }
  [pscustomobject]@{ Time = (logTime $stamp.Value); Code = $last.Groups[1].Value.ToLowerInvariant(); Detected = $detected; Repaired = $repaired }
}
# DISM's error codes, as Microsoft's servicing and upgrade error lists give them.
function dismMeaning([string]$code) {
  switch ($code) {
    '0x800f081f' { 'it could not find the files to repair from' }
    '0x800f0906' { 'the files to repair from could not be downloaded' }
    '0x800f0950' { 'it could not get the files it needed, which a policy that points Windows at a company update server often causes' }
    '0x80070070' { 'there is not enough free space' }
    '0x80073712' { 'the component store is damaged beyond what it could repair' }
    '0x800f0831' { 'the component store is damaged' }
    default { 'see C:\Windows\Logs\DISM\dism.log for the reason' }
  }
}
# What to do when DISM and SFC cannot repair the files themselves: repair from the Windows download.
function nextFromIso {
  next 'Download the Windows ISO of the same version, language and edition from microsoft.com/software-download, open it (say it becomes drive E:), and in an administrator Command Prompt run DISM /Online /Cleanup-Image /RestoreHealth /Source:wim:E:\sources\install.wim:1 /LimitAccess and then sfc /scannow. Use esd: and install.esd if that is the file, and DISM /Get-WimInfo /WimFile:E:\sources\install.wim shows the number of your edition.'
  next 'If that fails too, run setup.exe from the ISO and choose to keep personal files and apps; this reinstalls Windows over itself.'
}
