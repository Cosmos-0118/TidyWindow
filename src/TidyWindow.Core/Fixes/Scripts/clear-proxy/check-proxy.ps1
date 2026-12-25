# Inspects Windows user proxy settings, PAC setup script, group policies, WinHTTP proxy and environment variables,
# tests whether any configured proxy or PAC script actually answers, and checks what apps use through the system proxy. Nothing is changed.
#use user-proxy

$settings = Microsoft.PowerShell.Management\Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue
$enabled = [bool]($settings -and $settings.ProxyEnable -eq 1)
$server = if ($settings -and $settings.ProxyServer) { [string]$settings.ProxyServer } else { '' }
$pac = if ($settings -and $settings.AutoConfigURL) { [string]$settings.AutoConfigURL } else { '' }

say ('Use a proxy server: ' + $(if ($enabled) { 'on' } else { 'off' }))
say ('Proxy address: ' + $(if ($server) { $server } else { 'none' }))
say ('Setup script address (PAC): ' + $(if ($pac) { $pac } else { 'none' }))

if ((manualProxyDead)) { if ($server) { problem ('Windows is set to use the proxy ' + $server + ', but nothing responds there.') } else { problem 'Use a proxy server is turned on, but no proxy address is set.' } }
elseif ($enabled) { maybe ('Windows uses the proxy ' + $server + ', and it responds. If you did not set it, tick the option to turn it off anyway.') 'force' }
if ((setupScriptDead)) { problem ('The proxy setup script (' + $pac + ') cannot be reached.') }
elseif ($pac) { maybe ('A proxy setup script (' + $pac + ') is set and can be reached. If you did not set it, tick the option to turn it off anyway.') 'force' }

foreach ($variable in 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY') {
  $value = [Environment]::GetEnvironmentVariable($variable)
  if ($value) {
    maybe ($variable + ' is set to ' + $value + ' (used by git, npm and pip). This fix does not change it.')
  }
}

$policies = @(proxyPolicies @('HKLM', 'HKCU'))
foreach ($pol in $policies) {
  $desc = ($pol.Server + ' ' + $pol.Pac).Trim()
  say ('A policy in ' + $pol.Hive + ' forces proxy settings: ' + $(if ($desc) { $desc } else { 'ProxyEnable=' + $pol.Enable }))
  if ($pol.Server -and -not (testProxyPort $pol.Server 2500)) {
    problem ('A group policy in ' + $pol.Hive + ' forces a proxy (' + $pol.Server + ') that does not respond.')
    next 'Only the organisation or tool that set the group policy can remove it.'
  } else {
    maybe ('A group policy in ' + $pol.Hive + ' forces proxy settings. This fix cannot remove policies.')
  }
}

$wh = winHttpProxy
if ($wh) {
  say ('The proxy for Windows services (WinHTTP): ' + $wh)
  if (testProxyPort $wh 2500) {
    maybe ('Windows services (such as Windows Update) use a separate proxy (WinHTTP) ' + $wh + '.')
  } else {
    maybe ('The WinHTTP proxy for Windows services (' + $wh + ') does not respond.')
    next 'Run Reset the network stack with the system proxy option to clear the WinHTTP proxy.'
  }
} else { say 'The proxy for Windows services (WinHTTP): none' }

# Verify through the actual system proxy that Windows apps use.
$target = [uri]'http://www.msftconnecttest.com/connecttest.txt'
$effective = [System.Net.WebRequest]::GetSystemWebProxy().GetProxy($target)
if ($effective.AbsoluteUri -eq $target.AbsoluteUri) {
  say 'Apps that use the Windows proxy settings connect directly.'
  if ($script:wrong -eq 0) { good 'No dead proxy is active and apps connect directly.' }
} else {
  say ('Apps that use the Windows proxy settings go through ' + $effective.AbsoluteUri + '.')
  if ($script:wrong -eq 0) {
    if (testProxyPort $effective.Authority 2500) {
      maybe ('Apps reach the internet through ' + $effective.AbsoluteUri + ', which responds.') 'force'
    } else {
      problem ('Apps are routed through ' + $effective.AbsoluteUri + ', which does not respond.')
    }
  }
}
finish
