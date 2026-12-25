# Checks whether any Start menu, taskbar, search or Settings app is missing or damaged for this account. Nothing is changed.
#use start-menu-check
$issues = shellPackageIssues
if ($issues.Missing.Count -gt 0) {
  say ('Missing shell packages: ' + ($issues.Missing -join ', ') + '.')
  problem 'Part of the Start menu or taskbar is not registered for your account.'
}
if ($issues.Damaged.Count -gt 0) {
  say ('Damaged shell packages: ' + ($issues.Damaged -join ', ') + '.')
  problem 'Part of the Start menu or taskbar is damaged.'
}
if ($issues.Missing.Count -eq 0 -and $issues.Damaged.Count -eq 0) {
  good 'All Start menu and taskbar apps are registered and healthy.'
}
finish
