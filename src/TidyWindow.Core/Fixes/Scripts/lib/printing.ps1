#use net, events
# Asks Windows about printing, but never waits more than a few seconds: a print service that hangs makes these questions hang with it. $null when it did not answer.
function askPrinting([string]$class) {
  $shell = [PowerShell]::Create()
  [void]$shell.AddCommand('CimCmdlets\Get-CimInstance').AddParameter('ClassName', $class).AddParameter('ErrorAction', 'Stop')
  $handle = $shell.BeginInvoke()
  if (-not $handle.AsyncWaitHandle.WaitOne(7000)) { return $null }
  return ,@($shell.EndInvoke($handle))
}
# Printers that only write a file or send a fax: there is no cable or paper to check.
function softwarePrinter($printer) { "$($printer.PortName)" -match '^(PORTPROMPT|nul|SHRFAX|XPSPort|FILE)' -or "$($printer.DriverName)" -match 'Print To PDF|XPS Document|OneNote|Fax' }
# Whether the print service can run, and whether it keeps crashing. True when printers can be asked about.
function reportSpooler([string]$option = '') {
  $spooler = Microsoft.PowerShell.Management\Get-Service -Name spooler -ErrorAction SilentlyContinue
  if (-not $spooler) { say 'This PC has no print service, so nothing can be printed from it.'; return $false }
  $stops = @(serviceStops 'spooler')
  $crashes = @(programCrashes 'spoolsv.exe')
  if ($stops.Count -gt 0 -or $crashes.Count -gt 0) {
    $text = 'The print service stopped by itself ' + [Math]::Max($stops.Count, $crashes.Count) + ' time(s) ' + (period 7)
    if ($crashes.Count -gt 0) { $text += ', last crashing in ' + $crashes[0].Properties[3].Value + ' (often part of a printer driver)' }
    past ($text + '. If it keeps crashing, remove printers you no longer use (Settings > Bluetooth & devices > Printers & scanners), then install the newest driver from the printer maker.')
  }
  if ($spooler.StartType -eq 'Disabled') { maybe 'The print service is turned off. Some security tools do that on PCs that never print.' $option; next 'To print from this PC, turn the print service on: run Clear stuck print jobs with its option to turn the service on.'; return $false }
  if ($spooler.Status -ne 'Running') { problem 'The print service is not running, so nothing can print.' $option; return $false }
  good 'The print service is running.'
  return $true
}
# Which printer has something wrong, and what it is.
function reportPrinters {
  $printers = askPrinting 'Win32_Printer'
  if ($null -eq $printers) { problem 'The print service does not answer. It is frozen.'; return }
  $real = @($printers | Microsoft.PowerShell.Core\Where-Object { -not (softwarePrinter $_) })
  # askPrinting hands over a whole list, so it is not wrapped in another one.
  $jobs = askPrinting 'Win32_PrintJob'
  if ($real.Count -eq 0) { say 'No printer is installed, apart from the ones that save to a file.' }
  elseif (@($printers | Microsoft.PowerShell.Core\Where-Object { $_.Default }).Count -eq 0) { maybe 'No printer is set as the default, or the default one is gone.'; next 'Choose a default printer under Settings > Bluetooth & devices > Printers & scanners.' }
  $ports = @()
  if ($real.Count -gt 0) { $ports = askPrinting 'Win32_TCPIPPrinterPort' }
  foreach ($printer in $printers) {
    $name = $printer.Name
    $waiting = @($jobs | Microsoft.PowerShell.Core\Where-Object { $_ -and "$($_.Name)".StartsWith($name + ',') })
    $stuck = @($waiting | Microsoft.PowerShell.Core\Where-Object { ([int]$_.StatusMask -band 2) -or ($_.TimeSubmitted -and $_.TimeSubmitted -lt [DateTime]::Now.AddMinutes(-10)) })
    if ($stuck.Count -gt 0) { problem "${name}: $($stuck.Count) document(s) are stuck in the print queue." }
    elseif ($waiting.Count -gt 0) { say "${name}: $($waiting.Count) document(s) are waiting to print." }
    if (softwarePrinter $printer) { continue }
    $state = [int]$printer.ExtendedPrinterStatus
    $fault = @{ 4 = 'is out of paper'; 6 = 'is out of toner or ink'; 7 = 'has a door or lid open'; 8 = 'has a paper jam' }[[int]$printer.DetectedErrorState]
    if ($printer.WorkOffline) { maybe "$name is set to work offline."; next "Open the print queue of $name and untick Use Printer Offline in the Printer menu." }
    elseif ($state -eq 7 -or [int]$printer.PrinterStatus -eq 7) { maybe "$name is offline. It may be switched off or not connected."; next "Switch $name on and check its cable or network." }
    elseif ($state -eq 8) { maybe "$name is paused."; next "Open the print queue of $name and untick Pause Printing." }
    elseif ($fault) { maybe "$name $fault." }
    elseif ($state -eq 9) { maybe "$name reports an error."; next "Look at the screen or lights of $name." }
    else { good "$name reports no fault." }
    $port = @($ports | Microsoft.PowerShell.Core\Where-Object { $_ -and $_.Name -eq $printer.PortName }) | Microsoft.PowerShell.Utility\Select-Object -First 1
    if ($port -and $port.HostAddress) {
      $number = if ([int]$port.Protocol -eq 2) { 515 } else { [int]$port.PortNumber }
      if ((tcpAnswers $port.HostAddress $number 1500) -or (tcpAnswers $port.HostAddress 631 1500)) { good "$name answers on the network at $($port.HostAddress)." }
      else { maybe "$name does not answer at $($port.HostAddress). It is off, or its address changed."; next "Switch $name on. If it has a new address, remove it and add it again, and reserve its address in the router." }
    } elseif ("$($printer.PortName)" -like 'WSD*' -and $state -eq 7) { next "$name uses a WSD port, which can lose a network printer. Remove it and add it again by its IP address." }
  }
}
