<p align="center">
  <img src="docs/icon.png" width="112" alt="Storage Cleaner icon">
</p>

<h1 align="center">Storage Cleaner</h1>

<p align="center">
  <b>See exactly what's eating your disk, and win the space back without breaking anything.</b><br>
  A fast, native, safety-first disk space analyzer and cleaner for Windows 11.
</p>

<p align="center">
  <a href="../../releases/latest"><b>⬇ Download the installer</b></a> ·
  <a href="#features">Features</a> ·
  <a href="#safety-first">Safety</a> ·
  <a href="#build-from-source">Build from source</a>
</p>

<p align="center">
  <img alt="Windows 11 x64" src="https://img.shields.io/badge/Windows-11%20x64-0078D4">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4">
  <img alt="WinUI 3" src="https://img.shields.io/badge/UI-WinUI%203-1f6feb">
  <img alt="MIT license" src="https://img.shields.io/badge/license-MIT-green">
</p>

<p align="center">
  <img src="docs/screenshots/treemap.png" width="900" alt="Storage Cleaner's treemap: every file drawn to scale, coloured by type">
</p>

---

Your drive says 92 % full. Where did it all go? **Storage Cleaner** scans a whole drive in
seconds, shows you where the space really went (largest-first lists, a zoomable treemap,
duplicate files, bloated apps), and helps you take it back. It never guesses, never deletes
anything you didn't confirm, and never tells you it freed space it didn't.

- ⚡ **Fast.** Reads directory entries in bulk straight from NTFS: a 1.3-million-file drive
  in about 12 seconds, and a saved scan reopens in under 3.
- 🗺️ **Visual.** A GPU-drawn treemap where every file's area is its size on disk. Spot the
  monster folder at a glance, then zoom in.
- 🧬 **Duplicate finder.** Finds byte-for-byte identical files with staged SHA-256 hashing,
  suggests which copy to keep, and **always keeps at least one**.
- 📦 **App uninstaller.** Lists every desktop and Store app with its *measured* size, and
  removes it the proper way, through Windows Installer, the app's own uninstaller or the
  Store, then checks that it's really gone.
- ♻️ **One-click wins.** The Dashboard itemises what you can reclaim right now (Recycle Bin,
  old temp files, duplicate copies, big apps), each with the button that does it.
- 🛡️ **Safe by design.** Windows, Program Files, your profile folders and anything you
  protect are off-limits. Every deletion is listed, confirmed, re-checked and logged.
- 🌙 **Native Windows 11 look.** WinUI 3, dark theme, Fluent design, keyboard and
  screen-reader friendly.
- 🔓 **Free and open source** (MIT). No ads, no telemetry, no account, no "upgrade to Pro".

## Screenshots

| | |
|---|---|
| **Dashboard**: your drives, and what you can reclaim right now | **Explorer**: largest-first browsing, search and multi-select |
| <img src="docs/screenshots/dashboard.png" alt="Dashboard with drives and potentially recoverable space"> | <img src="docs/screenshots/explorer.png" alt="Explorer listing a folder largest-first with four items selected"> |
| **Duplicates**: identical files grouped, with a suggested copy to keep | **Treemap**: the whole folder at a glance |
| <img src="docs/screenshots/duplicates.png" alt="Duplicate groups with Keep and Delete switches"> | <img src="docs/screenshots/treemap.png" alt="Treemap of a folder"> |

## Get it

1. Download **`StorageCleaner-Setup-x.y.z.exe`** from the [latest release](../../releases/latest).
2. Run it and press **Install**. No administrator rights are needed, and nothing else
   (.NET or other runtimes) has to be installed first.
3. Open **Storage Cleaner** from the Start Menu and press **Scan drive**.

> The installer isn't code-signed yet, so Windows SmartScreen may say *"Windows protected your
> PC"*. Choose **More info → Run anyway**. Uninstall anytime from Windows Settings → Apps.

## Safety first

Disk cleaners have a reputation for "cleaning" things that mattered. Storage Cleaner is built
around a handful of promises, and they're enforced in code and covered by tests:

| Promise | How |
|---|---|
| **Nothing is deleted without your confirmation** | Every deletion goes through one dialog that lists exactly what, where and how much. |
| **System-critical files are untouchable** | One safety policy blocks Windows, Program Files, page/hibernation files, drive roots, your standard folders and anything you protect. Risky areas need an extra tick. |
| **Links are never followed** | Junctions and symbolic links are recorded but never entered or deleted through; only the link itself can be removed. |
| **No silent failures** | Locked files (with the program holding them), access-denied items and changed files are reported one by one. |
| **Duplicates always keep a copy** | The delete button stays disabled while any group would lose every copy, and the engine re-checks that a kept copy still exists right before deleting. |
| **Apps are uninstalled, never "folder-deleted"** | Windows' own uninstall mechanism is used, then the result is verified. |
| **Freed space is measured, not assumed** | "Freed" counts only items verified gone, alongside the drive's measured free-space change. |
| **Recycle Bin by default** | Permanent deletion is an explicit choice, and if something can't go to the Recycle Bin it's left alone rather than deleted permanently. |

Every action and its real outcome is kept on the **Activity** page.

## Features

- **Dashboard:** drives with usage bars (cloud-synced virtual drives such as Google Drive are marked),
  scan a drive or folder with live progress, pause/resume/cancel, last-scan summary, largest files
  and folders.
- **Potentially recoverable** (Dashboard): itemised places where space could be freed, each with
  the action that frees it, and a total that says plainly that nothing has been freed yet:
  - **Recycle Bin**: its size, and emptying it after a confirmation.
  - **Temporary files**: your temp folder is measured fresh. Only top-level items with nothing
    inside them changed for 2 days (adjustable) are offered; newer ones may be in use and are
    left alone. **Clean up…** opens the normal delete dialog listing exactly those items.
  - **Duplicate files**: the redundant copies found by the last duplicate search, with a link
    to review them.
  - **Installed apps**: the five largest (measured where possible), with a link to the Apps page.
  - **Windows system files**: Windows cleans these itself, so this opens Windows' Storage
    settings rather than touching them.
- **Settings** (bottom of the navigation bar), saved to `%LOCALAPPDATA%\StorageCleaner\settings.json`:
  - Which option the delete dialog preselects (Recycle Bin or permanent). It only preselects;
    every deletion is still confirmed.
  - **Protected folders**: never deleted, nor anything inside them or any folder containing
    them; copies there are always kept in duplicate groups.
  - Large-item highlight thresholds, and the minimum age for temp cleanup.
  - Storage Cleaner's own data: delete other saved scans, forget remembered file hashes (both
    confirmed first, neither touches your files), open the data folder.
  - Administrator status and **Restart as administrator**.
- **Explorer:** browse the scan largest-first, drill into folders (double-click / Enter / Open),
  Back/Up (Backspace), breadcrumb, sort by name/size/type/modified, multi-select with total size,
  large-item highlighting, search the current folder and below by name (wildcards), type, size,
  age and location, copy paths, show in File Explorer, rescan a single folder.
- **Treemap:** the current folder drawn to scale (area = space on disk), nested folders with
  name/size headers, colours by file type with a legend. Point at a tile for its path, size, share
  and type; click to select, Ctrl+click to add, double-click (or Enter) to zoom into a folder,
  Backspace/Up to zoom out, breadcrumb to jump. Right-click for Zoom in / Show in Explorer page /
  Show in File Explorer / Copy path / Delete…. Items too small to see are merged into one
  "smaller items" tile. A whole 1.6-million-item drive lays out in about 20 ms (Win2D drawing,
  hover and selection redraw only the outlines). Reach it from the nav bar, the Explorer's
  **Treemap** button, or **View as treemap** on the Dashboard. Screen readers and UI automation
  see the current view's tiles as a selectable list.
- **Duplicates:** finds files with identical content among the scanned files (no second walk).
  Choose where to look (the whole scan or the Explorer's current folder), file type and minimum
  size. Files are grouped by exact size, hard links are recognised as one file, then the start
  and end of each file are compared, and only files that still match are read in full and
  compared by SHA-256. Hashes are remembered in `%LOCALAPPDATA%\StorageCleaner\hashes.bin`, so
  searching again is nearly instant. Groups are sorted by the space they could free.
  - Nothing is marked for deletion until you choose. Each copy has a **Keep / Delete** switch;
    **Apply suggestion** (per group or for all) marks every copy except the suggested one
    (Documents/Pictures/Videos/Music over Downloads/Desktop/temp, then a name without "(1)" or
    "- Copy", then the shorter path, then the oldest). If a copy is in Program Files, AppData,
    Windows or an app's folder, keeping all copies is suggested and nothing is applied.
  - **Delete marked…** is disabled while any group would lose every copy. The deletion engine
    checks this again independently, and right before deleting a copy it verifies that a kept
    copy still exists unchanged; if not, that copy is skipped and reported.
  - Files that couldn't be read or changed since the scan are listed, not silently dropped.
- **Apps:** every installed desktop app (registry: machine 64/32-bit and per-user) and Store app,
  largest first, with icon, publisher, version, install date and folder. Sizes are measured from
  the install folder (from the scan when it covers it) and marked **measured**; otherwise the
  publisher's registered size is shown, marked **reported**. Search, sort, and a switch for
  Windows components (system packages, frameworks, updates, hidden entries), which are listed but
  have no uninstall button. Shared runtimes (.NET, Visual C++, WebView2, …) and drivers carry a
  warning and need an extra tick.
  - **Uninstall…** never deletes an app's folder. It runs Windows' own mechanism: `msiexec /x
    {ProductCode}` for Windows Installer products, the app's registered uninstaller for other
    desktop apps, and the package manager for Store apps. The uninstaller's own windows and
    questions appear as usual; Storage Cleaner waits for it, including helper processes it hands
    off to, and can **stop waiting** (it never kills the uninstaller).
  - Afterwards it checks that the app is really no longer registered. "Uninstalled" is shown only
    then, with the measured free-space change; an uninstaller that finishes but leaves the app
    installed is reported as such, with no space claimed. A left-over folder is reported (not
    deleted) so you can review it.
  - Folders of installed apps get an "uninstall instead" caution in Explorer, Treemap and
    Duplicates; the list is refreshed whenever the Apps page reloads.
  - Each uninstall and its verified outcome is recorded on the Activity page.
- **Deleting** (Explorer or Treemap: **Delete…** button, Del key, or right-click → Delete…):
  - The confirmation lists exactly what will be deleted, where, and how much space. Protected
    items (Windows, Program Files itself, page file, volume roots, …) are shown separately with
    the reason and are never deleted. Risky items (program folders, AppData, cloud-synced files)
    need an extra tick before the button enables.
  - **Recycle Bin** (default; recoverable, space freed only when the bin is emptied) or
    **permanent** (frees space now). If Windows can't put something in the Recycle Bin, it is left
    untouched rather than silently deleted permanently.
  - Right before each item is touched it is checked again: it must still exist, still be allowed,
    still have the size and date you saw, and its folder must not have been swapped for a link.
  - Junctions and symbolic links are removed as links only; their targets are never touched.
  - Results show what really happened per item: space freed (only for items verified gone),
    measured free-space change per drive, files in use with the program holding them, items that
    need administrator rights, and, when running as administrator, deletion at next restart for
    files that stay locked.
  - Sizes are updated in the scan right away; partly deleted folders are rescanned.
- **Activity page:** every deletion and uninstall attempt and its real outcome, stored in
  `%LOCALAPPDATA%\StorageCleaner\activity.jsonl`.
- **Recycle Bin** (Dashboard and Activity): its size, and emptying it after a confirmation.
- **Scan cache:** every scan is saved to `%LOCALAPPDATA%\StorageCleaner\Cache` and reloaded on start
  (about 33 MB and under 3 s for a 1.6-million-item drive).

## Build from source

### Requirements

- Windows 11 (x64)
- .NET 10 SDK: `winget install Microsoft.DotNet.SDK.10`
- Visual Studio is optional. Everything builds from the command line.

### Build and run

```powershell
git clone https://github.com/HBotond99/storage-cleaner.git
cd storage-cleaner
dotnet build StorageCleaner.slnx
.\src\StorageCleaner.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\StorageCleaner.exe
```

or simply:

```powershell
dotnet run --project src\StorageCleaner.App
```

The app runs as a normal user. Use **Restart as administrator** on the dashboard to include
system and other-user folders in whole-drive scans.

### Build the installer

About 3 minutes:

```powershell
.uild-installer.ps1
```

This produces **`dist\StorageCleaner-Setup-1.0.0.exe`** (about 140 MB): one file to copy to any
64-bit Windows 11 PC. Nothing else needs to be installed there: .NET, the Windows App SDK and
everything else the app needs are inside it.

- Run it and press **Install**. It installs for the current user into
  `%LOCALAPPDATA%\Programs\Storage Cleaner`, with no administrator rights. It adds a Start Menu
  shortcut (a desktop shortcut is optional) and an entry in Windows' installed-apps list.
- Running a newer setup updates in place. The new files are unpacked next to the old ones and
  swapped in only when complete, so a failed update leaves the old version working. Settings,
  saved scans and the Activity log are kept.
- **Uninstall** from Windows Settings → Apps, from Storage Cleaner's own Apps page, or with
  `Uninstall.exe` in the program folder. It removes the program folder (only if it carries the
  setup's marker file), the shortcuts and the registry entry. Storage Cleaner's data in
  `%LOCALAPPDATA%\StorageCleaner` is kept unless you tick the box to remove it too.
- Silent use: `StorageCleaner-Setup-1.0.0.exe /quiet [/desktop] [/dir=PATH]` and
  `Uninstall.exe /uninstall /quiet [/removedata]`.
- The setup isn't code-signed, so on first run Windows SmartScreen may say "Windows protected
  your PC": choose **More info → Run anyway**.
- The icon is drawn by `tools/make_icon.py` (Pillow); rerun it to regenerate
  `src/StorageCleaner.App/Assets/StorageCleaner.ico`.

### Tests

```powershell
dotnet test --project tests\StorageCleaner.Tests
```

The tests create throw-away folders under `%TEMP%\StorageCleanerTests` only, covering junction
loops, links leaving the scan root, hard links, access-denied folders, paths over 260
characters, Unicode names, pause and cancel, and every safety-policy rule. Deletion tests cover
junctions inside deleted folders, folders swapped for links after confirmation, locked files,
changed files, read-only files, long paths, hard links, and a drive with no Recycle Bin (SUBST).
Items they put in the Recycle Bin are removed again by original path.

### Project layout

```
src/StorageCleaner.Core    scanning, safety policy, platform services (no UI, testable)
src/StorageCleaner.App     WinUI 3 app (MVVM)
tests/StorageCleaner.Tests xUnit v3 tests on real temp folders
installer/                 setup/uninstaller (Windows Forms, single file); built by build-installer.ps1
tools/make_icon.py         draws the app icon
```

See [ARCHITECTURE.md](ARCHITECTURE.md) for the design: the scanner, the safety policy, the
deletion engine, duplicates and uninstalling.

## Contributing

Issues and pull requests are welcome. Please keep the safety promises above intact: anything
that deletes must go through `SafetyPolicy` and `DeletionService`, and come with tests that run
only inside temporary sandbox folders.

## License

[MIT](LICENSE). Free to use, modify and share.
