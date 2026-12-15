# README artwork

Everything here is a real TidyWindow 5 capture or is composed from real captures. Nothing is mocked up.

| File | What it is |
| --- | --- |
| `hero-dark.png`, `hero-light.png` | 1600×920 banners: Install Hub (with a `PowerToys` search) in front of Tune on a soft gradient, with rounded corners and shadows. The dark one uses **Tokyo Night**, the light one **GitHub Light**. |
| `themes-showcase.png` | 1600×980 gallery of six themes (Tokyo Night, Catppuccin Mocha, Ember, GitHub Light, Catppuccin Latte, Risograph) on the Tune page, each labelled with its name and palette dots taken from `src/TidyWindow.Desktop/Theme/ThemeCatalog.cs`. |
| `<page>-dark.png`, `<page>-light.png` | 1280×800 captures of one page, in **Tokyo Night** (the default dark theme) and **GitHub Light** (the default light theme). Pages: `overview` (Package managers tab), `drift` (Drift guard tab), `install-hub`, `cleanup`, `tune`, `unstick`, `quiet`, `fixes`. |

The README shows each pair through a `<picture>` element, so GitHub picks the one that matches the reader's theme. Package versions, cleanup sizes and setting states are examples from the capture machine.

## Refreshing the artwork

The scripts live in a gitignored folder, so build the app into it first:

```powershell
dotnet restore TidyWindow.slnx --locked-mode
dotnet build src/TidyWindow.Desktop/TidyWindow.Desktop.csproj -c Release --no-restore --output artifacts/readme-capture
```

Use `dotnet build`, not `dotnet publish`: publishing leaves out the compiled pages (`*.xbf`) and `TidyWindow.Next.pri`.

A capture script has to do the following (the last refresh used Windows UI Automation from PowerShell):

1. Back up `%LOCALAPPDATA%\TidyWindow.Next\appearance.json`, write `{"followSystem":false,"themeId":"<id>","darkThemeId":"tokyo-night","lightThemeId":"github-light"}` for each theme, and restore the original in a `finally` block.
2. Launch `TidyWindow.Next.exe`, size the window so its visible frame is exactly 1280×800, and park the pointer at `(0, 0)`, outside the window, so the icon rail stays collapsed and nothing shows a hover state.
3. Navigate by accessibility names (`Overview`, `Install Hub`, `Cleanup`, `Tune`, `Unstick`, `Quiet Windows`, `Fixes`, and the `Drift guard` tab). For Install Hub, set the `Search packages` box to `PowerToys` and press `Search`; for Cleanup, wait until the scan has finished.
4. Capture the window with `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)` and crop it to `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)`. That drops the invisible 8px resize border and never includes the desktop, the taskbar or the pointer.
5. Compose the banners and the gallery with Pillow (`python -I compose.py`): gradient canvas and soft radial glow, 14px anti-aliased corners, a 1px rim highlight, layered drop shadows, Lanczos downsampling and `optimize=True`.

Rules for new captures:

- Look at every PNG before committing it: no spinners, blank areas, hover states, pointer, clipped headers, local paths or user names.
- Installed, Startup, Lab, Crashes, Scout, Logs and System info list this PC's own apps, paths and history, so they are deliberately not used.
- Capturing a page never requires running a clean, installing a package or applying a setting.
