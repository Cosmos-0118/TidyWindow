# Localization

How TidyWindow says things in more than one language. For translating, see [locales/README.md](../locales/README.md).

## Pieces

| Where | What |
| --- | --- |
| `locales/<code>/*.json` | The text. `en` is the source and is also embedded in `TidyWindow.Core`, so a deleted `locales` folder never leaves raw keys on screen. |
| `src/TidyWindow.Core/Localization/` | Loading, fallback, plurals, placeholders, the `L` facade and the saved choice. No dependencies, no WinUI. |
| `src/TidyWindow.Desktop/Shell/Localization/` | `LocalizationEngine` (switching) and `Loc` (XAML attached properties). |

## Using text

```csharp
L.Get("common.close")
L.Format("startup.could_not_be_changed", ("name", row.Name))
L.Plural("cleanup.files", count)
```

```xml
<TextBlock local:Loc.Text="nav.overview" />
<Button local:Loc.Content="common.close" local:Loc.ToolTip="common.close" />
```

Add the English to `locales/en/ui.json`. `LocalizationIntegrityTests` fails when a key is missing or unused, or when a call leaves a placeholder unfilled.

Rules worth knowing:

- **Logs stay in English.** `ActivityLog` entries are what a bug report carries. Never pass a localized string to `log.Write`.
- **Never compare or store shown text.** Keep a key, an enum or the English value and translate at display time. Names used as identifiers (icons, registry values, tab tags) are not text.
- **No translated text in `static readonly` fields.** Use a property (`=>`), or the first language is frozen in.
- Numbers and dates shown to a person use `L.Culture`; anything persisted, logged or passed to a command stays invariant.

## Replies from Core

A Core service keeps its English `Error`, `Note` or `Message`: logs, helper pipes and tests read it. Beside it, outcome records carry an optional `LocalizableText` (`ErrorKey`, `NoteKey`, `MessageKey`), which is a key with its arguments and survives JSON.

```csharp
return new(false, "That item is not on this PC.") { ErrorKey = LocalizableText.Get("reply.item_not_on_pc") };

toast.Show(outcome.ErrorKey?.Render() ?? outcome.Error);   // on screen
log.Write(..., outcome.Error);                              // always English
```

`LocalizableText.Get`, `Format` and `Plural` mirror `L`, so the integrity test checks their keys and placeholders the same way. A helper pipe's own failures are thrown as exceptions that carry their key: show `LocalizableText.Describe(ex)`, and log `ex` itself. A reply without a key is shown in English.

## Which language

`language.json` in `%LocalAppData%\TidyWindow.Next\` holds "follow Windows" or a chosen code. Lookups walk a fallback chain (`pt-BR` → `pt` → `en`; Chinese falls back by script) and, within one language, the person's own file beats the shipped one key by key.

Sources, lowest first: embedded English, `{app}\locales\`, `%LocalAppData%\TidyWindow.Next\locales\`. The installer empties the app folder on upgrade, which is why custom files live in the profile. Files are capped at 2 MB and 16 levels, and a broken file only marks its own language.

## Switching live

`LocalizationEngine` swaps the immutable `Localizer`, then:

1. every live `ObservableState` (view model or row) is told to read again (`Relocalize`), overridden where a model keeps built text;
2. `Loc` updates the elements on screen. It holds an element only between `Loaded` and `Unloaded`, so nothing is leaked; an element that was away catches up when it loads. A property that code has since overwritten is left alone;
3. `LocalizationEngine.Changed` lets the window refill text it set from code.

A message already raised (a toast, the result line of a finished operation) keeps the language it was made in.

## Translation status

`LocaleMetadata.Percent` counts interface and catalog strings together. The picker shows it for a language below 100%, and `LocalizationIntegrityTests` holds the table in [locales/README.md](../locales/README.md#status) to the same counts. `locales/README.md` is deliberately left out of the CI ignore rules, so editing the table by hand is caught.

## Catalog overlays

The six catalogs stay the only source of what a rule, fix or tweak *does*. Overlay files are looked up by id for prose alone (`groups`, `topics`, `name`, `short`, `area`, `detail`, `summary`, `lead`, `effect`, `brief`, `note`, `work`, `duration`, `button`, `when`, `does`, `notice`, `speed`, option `label`/`detail`, step `title`, and the `text`/`detail` of what a fix `changes` and `keeps`, filed under the English words with dashes). Every other field is dropped while loading. Fix steps carry an `id` so reordering them does not shift translations. `locales/en` must match the catalogs exactly; a test enforces it, so **edit both when you change a catalog**.

## Pseudo-localization

Run with `TIDYWINDOW_PSEUDOLOC=1` to see English accented, padded and bracketed (`[Óṽéŕṽíéŵ ~~]`). Text without brackets was never externalized; clipped text has no room for a longer language.

## Right to left

`_meta.direction: "rtl"` sets `FlowDirection` on the window content and on dialogs, at startup and whenever the language changes. WinUI mirrors the whole subtree, including composition clips and offsets, so the sidebar reveal, orb menu and treemap keep left-to-right maths. The system caption buttons do not move, so `MainWindow.ApplyDirection` swaps the title-bar padding. Command output, the loading overlay's art and log, and the `FixIcon` / `StorageIcon` shapes stay left to right. No right-to-left language ships yet, so check those places on screen before adding one.

## Still in English

- Core replies without a key: Windows, Win32, WinGet, MSI, DISM and PowerShell failure text, safety refusals that name registry or file detail, most startup-lock and "why it cannot be changed" reasons, and the Fixes, Cleanup, Repair, Paths, Install and Packages pages' own results.
- Several different notes joined into one, and Unstick replies built from parts (a program left holding the clipboard, a close that Windows refused).
- The activity log, crash records and copied support details, on purpose.
