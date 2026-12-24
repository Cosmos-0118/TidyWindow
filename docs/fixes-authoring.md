# Writing a fix

How the fixes in `src/TidyWindow.Core/Fixes` are built, and the bar each one has to meet. The research behind the individual fixes is in [fixes-research.md](fixes-research.md).

## The idea

A fix is not a list of commands. It is a small investigation that ends with proof:

1. **Check.** Find out what is really wrong, and say it in words a person understands.
2. **Repair, lightest first.** Do only what the check says is needed.
3. **Verify.** Look again, with the same eyes as the check.
4. **Escalate.** If it is still wrong, do the stronger repair, and verify again.
5. **Verdict.** What was fixed, what is still wrong, and what the person should do next.

A person who runs a fix has a reason: they see the symptom, even when no check can (a frozen Start menu leaves no trace). So the light repair, one that costs a few seconds and loses nothing, runs whenever the fix is run. What is gated on evidence is the rest: anything that resets, re-registers, deletes, changes a setting, drops a connection for long or takes minutes. A person whose problem remains must be told so, with the next thing to try. A fix never says it worked because its commands ended with 0.

**History is not state.** Event logs tell a check what went wrong before; the same entries are still there after the repair. So every look into a log starts at `(since 7)` from `lib/say`: some days back, but never before the fix started (in a verification) or last ran (in a scan). `period 7` says the same in words.

**A verification is the same script as the check.** What the check found drops out of the verdict once a verification has run, so a verification that looks at less makes a problem disappear without solving it. Use the check's script for both; `verifying` is true in the second run, for the few that must first wait for something to start.

## Where things are

| What | Where |
| --- | --- |
| The fixes of a tab | `Fixes/Catalog/windows.json`, `network.json`, `devices.json`, `apps.json` |
| The PowerShell of a step | `Fixes/Scripts/<fix-id>/<name>.ps1`, named in the catalog as `"script": "<fix-id>/<name>"` |
| Shared helpers | `Fixes/Scripts/lib/*.ps1`, pulled in with `#use say, net` in the script's opening comment |
| What a fix may run | `FixGuard` in `Fixes/FixModel.cs` |

`reset-dns` is the example to follow: one check script used for the scan, the first look and both verifications; repairs that touch only what the check found dead; a fallback that runs only when the first repair did not help.

## Fields of a step

- `phase`: `check`, `verify`, or nothing for a repair. The guard refuses a check or verification that uses any cmdlet that can change something.
- `warn: [1]` on every check and verification: 1 means "found a problem". Exit 0 is fine, 2 means "could not tell".
- `optional: true` on checks and verifications, unless there is no point in going on when it fails.
- `if`: the ids of earlier checks or verifications, joined with `|`. The step runs only when one of them found a problem or could not tell. `@id` names an option that makes it run anyway: `"if": "check-services|@always"`.
- `when`: option conditions, as before (`enable`, `!public`, `enable+bluetooth`).
- `scan: true`: the page runs this check by itself to find out whether the fix is needed. It must be a check with no `when` or `if`, work **without administrator rights**, and end within about 10 seconds on a slow PC.
- `always: true`: puts something back, and runs whatever happened. Every stopped service needs one, with the same `if` as the stop or none.
- `uninterruptible: true`: ending it half way does harm (a device that is off, DISM).

Fields of a fix: `short` (the name on its card, at most 32 characters, when the full name is longer; a fix that only looks is called by the problem: "No sound"), `does` (the line under that name when `lead` does not fit it, as for a fix called by its problem), `lead` (what it is for in one line of at most 72 characters, without repeating the name), `brief` (the one thing to know about what it changes, at most 56 characters and no full stop; a careful fix names its trade-off here, because it is what the person agrees to), `changes` and `keeps` (what it changes and what it leaves alone, as points of a short `text` and, when needed, a `detail`; `changes` is empty only for a fix that never changes anything), `note` (one more thing worth knowing), `work` (the name of the main stage when "Repair" does not fit, as for a restore point), `area` (what the page's own check looks at, as a thing: "Clock", not "Fix the clock"; needed exactly when a step has `scan`), `keywords` (what people type: error codes, symptoms, everyday words; searched, not shown) and `then` (ids of the fixes to try next when this one did not help).

## Writing a script

- The file starts with a comment that says in one or two plain sentences what it does. People see it on the page. Then `#use ...`. Then the code.
- Findings are said with `good`, `problem`, `maybe`, `fixed` and `next` from `lib/say`; everything else with `say`. End a check with `finish`. Do not write your own `try` around a whole script: `lib/say` already ends it with 2.
- `problem 'Windows Audio is turned off.' 'enable'`: the second text names the options of the fix that deal with it, so the page ticks them.
- `problem` is only for something that is really wrong and that this fix, or a named next step, deals with. Something that may be on purpose (a muted speaker, a VPN, a device switched off by hand, a service that starts on demand and is stopped now) is `maybe` or `say`. **A false alarm on a healthy PC is the worst bug a check can have.**
- `past` is for something the logs tell, such as crashes, with what to do if it goes on. It is still said after a repair; everything else a check found is taken back by the verification.
- `fixed` is only said after it was really done. `next` is one instruction the person can follow.
- One finding, one sentence, in plain words. Name the thing ("Realtek Audio", "Wi-Fi"), not the code alone. No jargon without what it means. No typographic quotes in scripts: PowerShell treats them as quotes.
- Name the module of every cmdlet: `Microsoft.PowerShell.Management\Get-Service`. The guard refuses a step otherwise.
- Wrap calls that return a list in `@( )`. Windows PowerShell 5.1 unrolls lists, and `.Count` of a single CIM object is empty.
- Everything runs in Windows PowerShell 5.1. It must work on Windows 10 22H2 and Windows 11, on a display language other than English (never match translated text; use numbers, ids and property names), and on a PC that lacks the thing entirely (no Wi-Fi, no printer, no Store).
- Never swallow a failure silently. If something could not be done, say what and why.
- The whole text, helpers included, stays under 30,000 characters.
- Use what is known before a repair: read event logs (`lib/events`), service states, device error codes, policy values. The more a check knows, the less a repair has to touch.

## The guard

Anything a script or step newly needs (a service, a program, a module, a folder) is added to the lists in `FixModel.cs` as narrowly as possible, with a comment that says why. Do not loosen a rule to make a script pass. Nothing downloads, nothing changes the firewall, nothing deletes with `Remove-Item`, nothing touches BitLocker, boot settings, activation or an account's passwords.

## Tests

`FixEngineTests` holds the rules every fix must meet (it checks first, it proves its repair, every script is used). `WindowsTabTests`, `NetworkTabTests`, `DevicesTabTests`, `AppsTabTests` and `DeepFixesTests` hold what each fix promises. When a fix gets better, its tests change with it: assert the behaviour that matters (what is gated by what, what is never touched, what is put back), not a sentence. The words for translation in `locales/en/fixes.json` follow the catalog.
