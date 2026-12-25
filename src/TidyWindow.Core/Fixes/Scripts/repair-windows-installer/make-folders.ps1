# Creates the two folders installs need, only when one is missing: the Windows temporary folder and the store of setup files.
#use say
$temp = (Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' -ErrorAction SilentlyContinue).TEMP
$made = 0
foreach ($folder in $temp, "$env:SystemRoot\Installer") {
  if (-not $folder -or [IO.Directory]::Exists($folder)) { continue }
  $null = Microsoft.PowerShell.Management\New-Item -ItemType Directory -Path $folder -Force
  fixed ('Created the missing folder ' + $folder + '.'); $made++
}
if ($made -eq 0) { say 'Both folders are there, so nothing was created.' }
