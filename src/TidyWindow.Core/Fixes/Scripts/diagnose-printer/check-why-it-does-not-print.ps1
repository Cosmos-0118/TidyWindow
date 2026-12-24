# Finds out why the printer does not print: the print service, the queue, each printer's state and network address, and printer driver errors.
#use printing
if (reportSpooler) { reportPrinters }
$plugins = @(recent 'Microsoft-Windows-PrintService/Admin' 'Microsoft-Windows-PrintService' @(808) 7)
if ($plugins.Count -gt 0) {
  maybe "Part of a printer driver failed to load $($plugins.Count) time(s) $(period 7)."
  next 'Install the newest driver from the printer maker, or remove the printer and add it again.'
}
$mode = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' -Name LegacyDefaultPrinterMode -ErrorAction SilentlyContinue).LegacyDefaultPrinterMode
if ($mode -eq 0) { say 'Windows manages the default printer: it is the one used last.' }
if ($script:wrong -gt 0) { next 'Run Clear stuck print jobs.' }
finish
