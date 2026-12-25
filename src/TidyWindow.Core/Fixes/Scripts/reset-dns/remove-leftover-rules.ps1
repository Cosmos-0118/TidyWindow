# Removes DNS name rules (NRPT) that send every name to a server that does not answer, which is what a removed VPN can leave behind.
# Rules for single domains, rules whose server answers, and rules that come from a policy are left alone.
#use net
$removed = 0
foreach ($rule in @(DnsClient\Get-DnsClientNrptRule -ErrorAction SilentlyContinue)) {
  $to = @($rule.NameServers | Microsoft.PowerShell.Core\Where-Object { $_ })
  if ($to.Count -eq 0 -or $rule.Namespace -notcontains '.') { continue }
  if (@($to | Microsoft.PowerShell.Core\Where-Object { tcpAnswers "$_" 53 1500 }).Count -gt 0) { continue }
  DnsClient\Remove-DnsClientNrptRule -Name $rule.Name -Force
  $removed++
  fixed "Removed the leftover rule that sent every website name to $($to -join ', ')."
}
if ($removed -eq 0) { say 'No leftover rule was found.' }
exit 0
