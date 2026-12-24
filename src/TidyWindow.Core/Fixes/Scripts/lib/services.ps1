#use say
# A service, or nothing when this PC does not have it.
function service([string]$name) { Microsoft.PowerShell.Management\Get-Service -Name $name -ErrorAction SilentlyContinue }
# Says whether a service can do its job. One that starts by itself must be running; one that starts on demand must only not be turned off.
# The option is the one of this fix that turns a disabled service back on.
function checkService([string]$name, [string]$option = '') {
  $s = service $name
  if (-not $s) { return }
  if ($s.StartType -eq 'Disabled') { problem ($s.DisplayName + ' is turned off, so Windows cannot start it.') $option }
  elseif ($s.Status -eq 'Running') { good ($s.DisplayName + ' is running.') }
  elseif ($s.StartType -eq 'Automatic') { problem ($s.DisplayName + ' should be running but is stopped.') }
  else { say ($s.DisplayName + ' is not running now. Windows starts it when it is needed.') }
}
