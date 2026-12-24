# Looks for what stops programs from installing or uninstalling: the Windows Installer service, an install that is still running or
# never finished, a pending restart, missing folders, policies and recent failures. Nothing is changed.
#use say, events, restart, msi
foreach ($fault in @(installerFaults)) { problem $fault 'register' }
$s = Microsoft.PowerShell.Management\Get-Service -Name msiserver -ErrorAction SilentlyContinue
if ($s -and $s.StartType -eq 'Disabled') { problem 'The Windows Installer service is turned off, so no program can be installed or removed (error 1601).' 'enable' }
$starts = @(installerStartFailures)
if ($starts.Count -gt 0) { maybe ('The Windows Installer service failed to start ' + $starts.Count + ' time(s) ' + (period 14) + '.') 'register' }

# The installer holds this lock only while it is installing something.
$busy = $false
try { [Threading.Mutex]::OpenExisting('Global\_MSIExecute').Dispose(); $busy = $true } catch [UnauthorizedAccessException] { $busy = $true } catch { }
if ($busy) { maybe 'An installation is running right now. Starting another one gives error 1618.'; next 'Let it finish. If nothing is visibly installing after a few minutes, restart Windows.' }
elseif (Microsoft.PowerShell.Management\Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress') { maybe 'An earlier installation was interrupted and is still marked as running.'; next 'Restart Windows so the interrupted installation is finished or rolled back.' }
$why = pendingRestart
if ($why) { maybe ('Windows says ' + $why + '. Some setups refuse to run until then.'); next 'Restart Windows, then try the install again.' }

$temp = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' -ErrorAction SilentlyContinue).TEMP
if ($temp -and -not [IO.Directory]::Exists($temp)) { problem ('The Windows temporary folder ' + $temp + ' is missing, so setups cannot unpack their files.') }
if ($env:TEMP -and -not [IO.Directory]::Exists($env:TEMP)) { problem ('Your temporary folder ' + $env:TEMP + ' is missing, so setups cannot unpack their files.'); next ('Create the folder ' + $env:TEMP + ', or set TEMP back to its default under Environment Variables in System Properties.') }
if (-not [IO.Directory]::Exists("$env:SystemRoot\Installer")) { problem 'The folder where Windows keeps copies of setup files is missing, so programs cannot be repaired or removed.'; next 'Run the setup of each affected program again to repair it.' }
$policy = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Installer' -ErrorAction SilentlyContinue
if ($policy.DisableMSI -gt 0) { maybe 'A policy restricts Windows Installer, which gives error 1625.'; next 'If this is your own PC, undo the tool or policy that restricted installs.' }

# Installs (1033) and removals (1034) Windows Installer recorded with an error. 1602 is a person cancelling; 1641 and 3010 are success.
$failed = @(recent 'Application' 'MsiInstaller' @(1033, 1034) 14 200 | Microsoft.PowerShell.Core\Where-Object { [int]"0$($_.Properties[3].Value)" -notin 0, 1602, 1641, 3010 })
$seen = @{}
foreach ($entry in $failed) {
  $name = "$($entry.Properties[0].Value)"; $code = [int]"0$($entry.Properties[3].Value)"
  if ($seen[$name] -or $seen.Count -ge 4) { continue }
  $seen[$name] = $true
  $did = 'install'; if ($entry.Id -eq 1034) { $did = 'uninstall' }
  $text = $name + ' failed to ' + $did + ' on ' + $entry.TimeCreated.ToString('d') + ' with error ' + $code + '.'
  if ($code -eq 1601 -or $code -eq 1719) { problem $text 'register' } else { maybe $text }
  switch ($code) {
    1603 { next 'For error 1603: restart, then run the setup again as administrator. A log made with msiexec /i setup.msi /l*v log.txt names the failing step at the text value 3.' }
    1612 { next 'For error 1612 the original setup file is gone: use Microsoft''s Program Install and Uninstall troubleshooter (support.microsoft.com/help/17588), or get the same setup file again.' }
    1618 { next 'For error 1618: wait for the other installation to finish, or restart Windows.' }
    1625 { next 'For error 1625: a policy forbids this install.' }
    1632 { next 'For error 1632: the temporary folder is full or cannot be written to; free space and check the TEMP setting.' }
    1638 { next 'For error 1638: another version is installed; remove it first.' }
  }
}
if ($script:wrong -eq 0) { good 'The Windows Installer service is set up correctly and its folders are there.' }
finish
