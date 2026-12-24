# Resets the Windows Security app's own UI data without changing Microsoft Defender antivirus settings or exclusions.
#use apps
$package = app 'Microsoft.SecHealthUI'
if ($package) {
  Appx\Reset-AppxPackage -Package $package.PackageFullName
  say "Reset $($package.Name) app data."
} else {
  say 'Windows Security is not registered, so there is no app data to reset.'
}
exit 0
