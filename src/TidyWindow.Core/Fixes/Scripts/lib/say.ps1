# What every script starts with: an unexpected error ends the step with 2 ("could not tell"), and findings are said in one fixed way.
$ErrorActionPreference = 'Stop'
$script:wrong = 0
trap { Microsoft.PowerShell.Utility\Write-Host ('Could not finish this step: ' + $_.Exception.Message); exit 2 }
# Written to the host, not the pipeline, so a function that says something can still return a value.
function say([string]$text) { Microsoft.PowerShell.Utility\Write-Host $text }
# Checked and fine.
function good([string]$text) { say "::good:: $text" }
# Something is wrong. The options are the ones of this fix that deal with it, so the page can tick them: problem 'Windows Audio is turned off.' 'enable'
function problem([string]$text, [string]$options = '') { $script:wrong++; if ($options) { say "::problem[$options]:: $text" } else { say "::problem:: $text" } }
# Unusual, but it may well be on purpose. Never counted as a problem.
function maybe([string]$text, [string]$options = '') { if ($options) { say "::maybe[$options]:: $text" } else { say "::maybe:: $text" } }
# As maybe, but the repair goes on as if it were wrong: a state that keeps this from working and that the person may have chosen, such as Airplane Mode.
function blocked([string]$text, [string]$options = '') { maybe $text $options; $script:wrong++ }
# Something that happened before, such as crashes in a log, with what to do if it goes on. It is still said after a repair, when a check's other findings are out of date.
function past([string]$text) { say "::past:: $text" }
# Something this step really put right.
function fixed([string]$text) { say "::fixed:: $text" }
# What is left for the person to do.
function next([string]$text) { say "::next:: $text" }
# The first line of what went wrong, without the stack that follows it: catch { say ('Could not ...: ' + (reason $_)) }
function reason($problem) { $e = $problem.Exception; while ($e.InnerException) { $e = $e.InnerException }; $e.Message.Split([char]10)[0].Trim() }
# Ends the step: 1 when a problem was said, 0 when not.
function finish { if ($script:wrong -gt 0) { exit 1 }; exit 0 }
# True while a repair is being verified, for the few checks that must first give something time to start.
function verifying { $env:TIDYWINDOW_PHASE -eq 'verify' }
# Where to start reading a log: some days back, but never before the fix started (when verifying) or last ran (in a scan). Every look into a log uses it.
function since([int]$days) {
  $start = [DateTime]::Now.AddDays(-$days)
  if ($env:TIDYWINDOW_SINCE) { $from = [DateTime]::Parse($env:TIDYWINDOW_SINCE, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToLocalTime(); if ($from -gt $start) { return $from } }
  $start
}
# The same in words, for a sentence: "in the last 7 days" or "since the last repair".
function period([int]$days) { if ((since $days) -gt [DateTime]::Now.AddDays(-$days).AddMinutes(1)) { 'since the last repair' } else { "in the last $days days" } }
