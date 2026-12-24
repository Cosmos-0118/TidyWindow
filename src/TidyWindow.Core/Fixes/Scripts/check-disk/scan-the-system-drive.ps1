# Scans the file system of the Windows drive while it is in use (the same online scan as chkdsk /scan). Nothing is changed.
#use say
$letter = $env:SystemDrive.Substring(0, 1)
say 'Scanning the drive. Windows shows no progress for this, so expect a quiet minute or two.'
$result = Storage\Repair-Volume -DriveLetter $letter -Scan
say "Result: $result"
if ("$result" -eq 'NoErrorsFound') { good ('The file system on ' + $letter + ': has no errors.') }
else {
  problem ('The scan found errors in the file system on ' + $letter + ': (' + $result + ').')
  next ('Open an administrator Command Prompt, run chkdsk ' + $letter + ': /f, answer Y, and restart so Windows repairs the drive.')
}
finish
