# Cleanup: project folders

Implementation decision, December 2026. Build output and package caches in code projects are often the largest thing on a developer's drive, and none of Cleanup's catalog rules can reach them, because they live wherever the person keeps their code. **Project folders** on the Cleanup page lets the person name those places. Cleanup then looks inside them for build output it can prove is rebuildable and lists it beside the catalog rules.

The usual tools for this match folders by name next to a project file. That deletes committed `dist` bundles, hand-written `build` scripts, in-source CMake builds and Python virtual environments. Here, a name alone never matches.

## Three layers

**1. The added folder must be a sane place.** It is refused when it is a whole drive, does not exist, is a link or junction, is Visual Studio's installer data, sits inside `.git`, `.hg` or `.svn`, belongs to Windows or Program Files, or is (or holds) one of the person's own root folders such as the profile or Documents. A folder that holds projects, such as `C:\Users\<you>\Developer` or `Documents\Projects`, is accepted. The refusal says why in plain words. The list is saved to `%LOCALAPPDATA%\TidyWindow.Next\cleanup-project-folders.json`, and nested duplicates are merged.

**2. Two proofs for every candidate.** A folder counts as build output only when its project's own marker file is next to it (or above it) *and* the folder carries a signature only the build tool writes. The search goes at most 10 levels below the added folder, never follows a link and never walks into a folder it has matched.

| Ecosystem | Folders | Proof |
| --- | --- | --- |
| Rust | `target` | `Cargo.toml` beside it, and Cargo's own files inside (`CACHEDIR.TAG`, `.rustc_info.json`, `.cargo-lock`) |
| .NET | `obj`, `bin` | A `.csproj`, `.fsproj` or `.vbproj` beside it; `obj` holds NuGet's restore output or the compiler's caches, and `bin` has build output in Debug or Release and no source or script files of its own |
| Node.js and its frameworks | `node_modules`, `.next`, `.nuxt`, `.svelte-kit`, `.astro`, `.turbo`, `.parcel-cache`, `.vite`, `.angular\cache`, `.nx\cache` | `package.json` (or the framework's config file) beside it, and the package manager's or framework's own files inside. Generic `dist`, `build` and `out` folders are never matched. |
| C and C++ (CMake) | Out-of-source build folders | `CMakeCache.txt` and `CMakeFiles` inside, no `CMakeLists.txt` of its own. An in-source build is never matched. |
| Maven, Gradle | `target`, `build`, `.gradle` | The build file beside it and the tool's own layout inside |
| Dart and Flutter | `.dart_tool`, `build` | `pubspec.yaml` beside it |
| Python | `.pytest_cache`, `.mypy_cache`, `.ruff_cache`, `.tox`, `.nox`, `__pycache__` | Python files or a project file (`pyproject.toml`, `setup.py`, `requirements.txt` and similar) beside it; `__pycache__` only when every file in it is `.pyc` or `.pyo`. Virtual environments (`.venv`, `venv`) are never matched. |
| Zig | `.zig-cache`, `zig-cache`, `zig-out` | `build.zig` beside it |
| Unity | `Library`, `Temp`, `obj` | A Unity project beside it (`Assets` and `ProjectSettings\ProjectVersion.txt`); `Library` must also hold Unity's own files |
| Unreal Engine | `Intermediate`, `DerivedDataCache` | A `.uproject` beside it. `Binaries` and `Saved` are never matched. |
| Godot 4 | `.godot` | `project.godot` beside it and Godot's own files inside |
| Any tool | A folder with a standard `CACHEDIR.TAG` | The tag's exact 43-byte signature, and no project file or `pyvenv.cfg` inside (uv and virtualenv tag `.venv` too) |

**3. Universal checks, then Git.** A candidate with a link on the way to it, or with `.git`, `.hg` or `.svn` inside, is dropped, and so is the added folder itself. Git is then asked, per repository and read-only (`git ls-files`), whether it tracks any file inside each candidate. One tracked file is enough to leave the folder alone, since some projects commit their `bin`, `dist` or vendored `node_modules` on purpose. If Git is installed but errors or times out, the folder is left alone too.

## What the person sees

Findings appear under a **Projects** group, one row per project (its Git repository, or the outermost folder with project files), largest first. Rows are review items and are never ticked by default, so an idle project can be cleared without touching the one being worked on. Cleaning deletes the files and then removes each build folder once it is empty; a folder with a locked file is left in place with the rest of its contents. Build output is deleted, not held: every tool on the list rebuilds it.

The **Project folders** button in the page header opens the list (`Project folders (N)` once any are added). Cleanup scans again when the dialog closes after a change.
