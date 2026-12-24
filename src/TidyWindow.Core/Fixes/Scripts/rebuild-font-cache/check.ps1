# Looks at what makes fonts show wrongly: Windows' own font files, fonts that are listed but whose file is gone, and the font cache
# service. Nothing is changed.
#use say, services, events
$fonts = [IO.Path]::Combine($env:SystemRoot, 'Fonts')
$gone = @('segoeui.ttf', 'arial.ttf', 'tahoma.ttf', 'consola.ttf', 'segmdl2.ttf', 'seguisym.ttf' | Microsoft.PowerShell.Core\Where-Object { -not [IO.File]::Exists([IO.Path]::Combine($fonts, $_)) })
if ($gone.Count -gt 0) { problem ('Windows'' own font files are missing: ' + ($gone -join ', ') + '.'); next 'Run Repair Windows system files.' }
else { good 'The font files Windows itself draws with are there.' }
$listed = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts' -ErrorAction SilentlyContinue
$broken = @($listed.PSObject.Properties | Microsoft.PowerShell.Core\Where-Object { $_.Name -notlike 'PS*' -and "$($_.Value)" } | Microsoft.PowerShell.Core\Where-Object { $path = "$($_.Value)"; if (-not [IO.Path]::IsPathRooted($path)) { $path = [IO.Path]::Combine($fonts, $path) }; -not [IO.File]::Exists($path) } | Microsoft.PowerShell.Core\ForEach-Object { $_.Name })
if ($broken.Count -gt 0) { maybe ([string]$broken.Count + ' installed font(s) point to a file that is gone: ' + (@($broken | Microsoft.PowerShell.Utility\Select-Object -First 4) -join ', ') + '.'); next 'Install those fonts again, or remove them in Settings > Personalization > Fonts.' }
$s = service 'FontCache'
if ($s -and $s.StartType -eq 'Disabled') { maybe 'The Windows Font Cache Service is turned off, so fonts are read slowly every time.'; next 'Open services.msc and set Windows Font Cache Service to Automatic.' }
$stops = @(serviceStops 'FontCache', 'FontCache3.0.0.0' 14)
if ($stops.Count -gt 0) { maybe ('The font cache service stopped unexpectedly ' + $stops.Count + ' time(s) ' + (period 14) + '.') }
finish
