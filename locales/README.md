# Translating TidyWindow

Everything the app says lives here as JSON. English (`en/`) is the source; every other language is a folder beside it.

## Status

How much of each shipped language is translated. A string counts when the language has it; the number does not say how good it is, or whether the English has been reworded since.

<!-- status:start -->
| Language | Code | Interface | Catalogs | Overall |
| --- | --- | ---: | ---: | ---: |
| [English](en/) | `en` | 100% | 100% | **100%** |
| [Italian](it/) | `it` | 100% | 100% | **100%** |
| [Russian](ru/) | `ru` | 100% | 100% | **100%** |
<!-- status:end -->

## Try a translation in five minutes

1. Open TidyWindow, go to **Settings → Language**.
2. Press **Export template** and save it as `<code>.json` (for example `fr.json` or `pt-BR.json`).
3. Open the file. Set `_meta` to your language, then translate the values (never the keys).
4. Press **Import…** and pick the file. The app switches to it at once.
5. Keep editing the copy under **Open folder** (`%LocalAppData%\TidyWindow.Next\locales\`) and press **Reload** to see each change without restarting.

The template holds the interface text only. To translate the fixes, tweaks and cleanup rules too, copy the other files from [`en/`](en/) into a `<code>/` folder. Settings shows the share of both that is done.

Anything you have not translated shows in English, so a half-finished file is perfectly usable. Your own files survive app updates and override a shipped language with the same code.

## What goes where

| File | What it holds |
| --- | --- |
| `ui.json` | Pages, buttons, dialogs, messages, Health and Crashes text |
| `cleanup.json` | Names and descriptions of the cleanup rules |
| `background.json` | Background items (Quiet Windows) |
| `tune.json` | Tune settings |
| `fixes.json` | Fixes, their options and step titles |
| `debloat.json` | Removable apps and Windows parts |
| `unstick.json` | Unstick actions |

A custom language is either one file (`<code>.json`, read as `ui.json`) or a folder `<code>/` holding any of the files above.

Catalog files translate words only. Anything else in them (paths, programs, arguments, registry keys) is ignored, so a translation can never change what the app does.

## `_meta`

```json
"_meta": {
  "code": "fr",
  "name": "Français",
  "englishName": "French",
  "direction": "ltr",
  "authors": ["Your name"],
  "schemaVersion": 1
}
```

`code` is a BCP-47 code and must match the folder or file name. `direction` is `ltr` or `rtl`. Names in `authors` are shown in Settings.

## Placeholders

`{name}`, `{count}` and the like are filled in by the app. Keep every one, and move them wherever your grammar needs them. Write `{{` or `}}` for a literal brace. Formats such as `{count:N0}` are not supported: numbers and dates arrive already formatted.

## Plurals

Keys ending in `.one`, `.other` and so on are forms of one sentence. Add the forms your language uses, as named by the [Unicode plural rules](https://cldr.unicode.org/index/cldr-spec/plural-rules): `.zero`, `.one`, `.two`, `.few`, `.many`, `.other`. `.other` is required; `.zero`, when present, is used for exactly zero.

```json
"cleanup.files.one": "{count} fichier",
"cleanup.files.other": "{count} fichiers"
```

## Keys

Keys are flat, lowercase and dotted: `<area>.<first words of the English>`. `common.*` is shared between pages. `crashes.code.*` explains Windows error codes and `doing.*` finishes the sentence "TidyWindow could not finish …".

## Sending it in

1. Copy your files to `locales/<code>/`.
2. Run `dotnet test TidyWindow.slnx --filter FullyQualifiedName~Localization`. It checks JSON, duplicate keys, `_meta`, placeholders and plural forms, and names each problem.
3. Refresh the [status table](#status), then commit it with your files. In PowerShell:

   ```powershell
   $env:TIDYWINDOW_UPDATE_LOCALE_STATUS = '1'
   dotnet test TidyWindow.slnx --filter FullyQualifiedName~translation_status
   Remove-Item Env:TIDYWINDOW_UPDATE_LOCALE_STATUS
   ```

4. Open a pull request. No code change is needed: the build picks up the new folder by itself.
