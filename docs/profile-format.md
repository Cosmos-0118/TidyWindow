# TidyWindow profile format (`.tidywindow`)

A profile is a small text file that says what a Windows setup should look like: which TidyWindow tweaks are on, which background items and apps are off, which packages are installed, and a few folders on the user's PATH. **Export profile** on Overview → Drift guard writes one from the current PC. **Import** reads one, shows what it would change here, and applies only the sections the person ticks.

This page is the whole specification. A person or an AI agent can write a valid file by hand from it.

## At a glance

- UTF-8 JSON (a byte-order mark is accepted), extension `.tidywindow` (`.json` is also accepted on import).
- Property names are camelCase; **reading ignores case** (`Tune`, `tune` and `TUNE` are the same), for property names and for `manager` values.
- Comments (`//`, `/* */`) and trailing commas are tolerated when reading. They are never written.
- Only `format` is required. `schemaVersion` should be present; if it is missing, `1` is assumed with a note.
- **Every section is optional.** A section that is absent is left alone on import. An empty list means "nothing to do for this section", not "undo it".
- Files up to 2 MB are read; sections up to 5,000 entries.

## Minimal file

```json
{
  "format": "tidywindow-profile",
  "schemaVersion": 1,
  "tune": ["classic-menu"]
}
```

## Complete file

```json
{
  "format": "tidywindow-profile",
  "schemaVersion": 1,
  "name": "My Clean Windows 11",
  "description": "Quiet, no preinstalled apps, my usual tools",
  "exportedAt": "2026-12-15T12:30:00+05:30",
  "appVersion": "5.1.0",
  "source": {
    "windows": "Windows 11 Pro 24H2 (26100.3775)",
    "build": 26100,
    "revision": 3775
  },
  "tune": ["classic-menu"],
  "quiet": ["recall-snapshots"],
  "debloat": ["copilot-app"],
  "packages": [
    { "manager": "winget", "id": "Git.Git", "name": "Git" },
    { "manager": "chocolatey", "id": "7zip" },
    { "manager": "scoop", "id": "vlc" }
  ],
  "scoopBuckets": ["extras"],
  "paths": {
    "user": ["%USERPROFILE%\\.cargo\\bin"]
  },
  "terminal": {
    "configured": true
  }
}
```

## Fields

| Field | Type | Meaning |
| --- | --- | --- |
| `format` | string, required | Must be `tidywindow-profile` (any case). Anything else is refused: this is how a different JSON file is told apart. |
| `schemaVersion` | whole number ≥ 1 | This document is version **1**. A larger number is refused with a message to update TidyWindow; nothing is guessed. |
| `name`, `description` | string | Shown in the import preview. Cut to 120 and 500 characters. |
| `exportedAt` | ISO 8601 date-time | Informational. |
| `appVersion` | string | The TidyWindow that wrote the file. Informational. |
| `source` | object | `windows` (text), `build`, `revision` (numbers). Informational only; nothing on the importing PC is decided from it. |
| `tune` | list of ids | Tweaks from **Tune**, by catalog id. Imported by applying each tweak that is on this Windows build and not yet applied. |
| `quiet` | list of ids | Items from **Quiet Windows**, by catalog id. Imported by turning each off. |
| `debloat` | list of ids | Apps and components from **Debloat**, by catalog id. Imported by removing each that is installed. Needs administrator permission, asked once. |
| `packages` | list of `{ manager, id, name? }` | Apps to have installed. `manager` is `winget`, `chocolatey` (or `choco`) or `scoop`. `id` is that manager's own id. `name` is only a label. Missing packages are added to the Install queue; nothing installs until the queue runs it. |
| `scoopBuckets` | list of names | Scoop buckets to add (for example `extras`). Only buckets TidyWindow itself offers can be added, and Scoop and Git must be ready. `main` is always present. |
| `paths.user` | list of folders | Folders for the person's **own** PATH. Written with `%USERPROFILE%` for anything under the profile folder; expanded on import. Folders that do not exist on this PC are skipped with a note, never created. |
| `terminal` | object (or `true`) | `configured: true` means the terminal kit was set up where the file was made. Importing never sets it up (it installs apps and replaces terminal files); the preview points to the Terminal tab instead. |

There is no `startup` section: Startup items are specific to one PC's installed software.

### Where ids come from

- Tune: `src/TidyWindow.Core/Tune/tune-catalog.json`
- Quiet: `src/TidyWindow.Core/Background/background-catalog.json`
- Debloat: `src/TidyWindow.Core/Debloat/debloat-catalog.json`

An id is letters, digits, `.`, `_` and `-` (1–80 characters). Ids are matched ignoring case.

### Path rules

- Export turns `C:\Users\you\...` into `%USERPROFILE%\...` (case-insensitive) and leaves folders outside the profile as they are.
- Import fills in `%USERPROFILE%`, `%LOCALAPPDATA%` and `%APPDATA%` only. The result must be a whole local path such as `D:\Tools`. Network paths (`\\server\share`), device paths, relative paths and any other `%VARIABLE%` are skipped.
- An entry may not contain `;` (PATH separator) or control characters.

## What is reported, and how

Reading a file never changes anything. It gives errors (the file cannot be used) and warnings (something was skipped).

**Errors** — the file is refused, with the reason:

- empty file, or not valid JSON (the line is named)
- the top level is not an object
- `format` missing or not `tidywindow-profile`
- `schemaVersion` not a whole number ≥ 1, or newer than this TidyWindow understands
- a section of the wrong kind (`"tune": "classic"`, `"paths": []`, …)

**Warnings** — the entry is skipped and the rest is kept:

- an unknown property (`"tunes"`), so a typo is noticed rather than silently ignored
- an id, package id, bucket or folder that is not well formed, or a package whose `manager` is missing or unknown
- an id that is well formed but not in this version's catalog (shown in the preview as **unavailable**, never as an error)

The import preview then compares the file with this PC and shows, per section, `X to apply · Y already set · Z unavailable`. Importing the same profile twice changes nothing the second time.

## Security guarantees

A profile can only **select** things TidyWindow already knows how to do. It cannot carry anything to run.

- No registry paths, values, commands, scripts, URLs or file contents are read from a profile. Every `tune`, `quiet` and `debloat` id is looked up in the shipped catalogs; unknown ids do nothing.
- Every change is made by the same manager the page itself uses (`TuneManager`, `BackgroundManager`, `DebloatManager`, the install queue, `PathDoctor`), so the administrator permission prompt, the protected copies and Undo are exactly what they are on those pages. TidyWindow itself never runs elevated.
- Package ids are checked against a strict pattern and passed to the package manager as a separate argument, never through a shell.
- Scoop buckets come from TidyWindow's own list; a URL in a profile is never used.
- A declined permission prompt stops the import and leaves what was done so far; nothing is left half applied within one entry.

## Guidance for AI agents writing profiles

1. Write only the sections the user asked for. Leave the others out; do not write empty lists "to be safe".
2. Use ids from the catalogs listed above. Do not invent ids. If unsure whether one exists, leave it out: an unknown id is skipped, but it clutters the preview.
3. Use `manager` + `id` exactly as the manager lists them (`winget list`, `choco list`, `scoop list`). Prefer winget ids such as `Git.Git`.
4. Write folders under the user's profile as `%USERPROFILE%\...`, with backslashes escaped in JSON (`"%USERPROFILE%\\bin"`).
5. Do not put commands, registry keys, URLs or secrets anywhere. They are ignored at best.
6. Set `"schemaVersion": 1` and `"format": "tidywindow-profile"`. The rest of the header (`name`, `description`) is for people.
7. Tell the user to open **Overview → Drift guard → Import**, review the preview, and tick what to apply. Never describe an import as automatic.
