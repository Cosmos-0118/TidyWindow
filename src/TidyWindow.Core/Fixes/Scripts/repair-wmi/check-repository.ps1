# Lets Windows check the files WMI keeps its information in (winmgmt /verifyrepository). Needs administrator rights and changes
# nothing.
#use say
$said = @(& "$env:SystemRoot\System32\wbem\winmgmt.exe" /verifyrepository) -join ' '
$code = $LASTEXITCODE
say $said
if ($said -match 'inconsistent' -and $said -notmatch 'is consistent') { problem 'The WMI repository is inconsistent.'; exit 1 }
if ($code -ne 0) { say ('The check ended with code ' + $code + ' and could not tell whether the repository is sound.'); exit 2 }
good 'The WMI repository is consistent.'
