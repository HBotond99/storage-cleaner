# Storage Cleaner: Architecture

The design the app was built from, in seven stages. Where the implementation differs from the
original plan, the text says so (*as built*).

---

## 1. Architecture

```
StorageCleaner.sln
├─ src/StorageCleaner.Core        (class library, no UI; all logic, fully unit-testable)
│   ├─ Scanning/      NtDirectoryEnumerator, ParallelScanner, ScanTree, ScanCache
│   ├─ Safety/        SafetyPolicy (path classification), KnownLocations
│   ├─ Deletion/      DeletionPlan, DeletionService, FileOperationRecycler,
│   │                 SafeTreeDeleter, LockInspector (Restart Manager)
│   ├─ Duplicates/    DuplicateFinder (staged pipeline), HashCache (binary file), KeepAdvisor
│   ├─ Apps/          Win32AppSource (registry), PackagedAppSource (MSIX),
│   │                 UninstallService
│   └─ System/        DriveService, ElevationService, Native (CsWin32 P/Invoke)
├─ src/StorageCleaner.App         (WinUI 3 desktop app, MVVM)
│   ├─ Views/         Shell, Dashboard, Explorer, Treemap, Duplicates, Apps,
│   │                 Activity, Settings, DeletionDialog
│   ├─ ViewModels/    one per view + shared ScanSession / SelectionService
│   └─ Controls/      TreemapControl (Win2D), SizeBar, Breadcrumb
└─ tests/StorageCleaner.Tests     (xUnit; real temp-folder fixtures)
```

**Layering:** Views → ViewModels → Core services. The UI never touches the file system
directly. Every destructive action goes through exactly one class, `DeletionService`,
and every path decision goes through exactly one class, `SafetyPolicy`.

**Shared scan model.** One `ScanSession` holds the scanned tree. The Explorer, Treemap,
Duplicates and Dashboard views all read from it, so a deletion in any view updates all of
them.

## 2. Technology choices

| Choice | Why |
|---|---|
| **.NET 10 (LTS) + C#** | Current long-term-support runtime with fast I/O, `Span<T>`, and good interop. |
| **WinUI 3 / Windows App SDK**, *unpackaged*, self-contained | Native Windows 11 look (Mica, Fluent controls, NavigationView). Unpackaged means plain `dotnet build` → `.exe` with no MSIX signing, and the app can restart itself elevated, which MSIX makes awkward. |
| **CommunityToolkit.Mvvm** | Source-generated observable properties and commands, so far less boilerplate. |
| **Win2D** (`Microsoft.Graphics.Win2D`) | GPU-drawn treemap. XAML shapes cannot handle 50k+ rectangles smoothly. Win2D can. |
| **Hand-written P/Invoke** | NtQueryDirectoryFile, IFileOperation, Restart Manager, Toolhelp and similar APIs. (*As built:* planned with CsWin32; the few signatures needed are declared directly.) |
| **SHA-256** | Used for both the partial (size + first/last 64 KB) and full content hashes. (*As built:* planned with an xxHash128 prefilter; SHA-256 at disk speed was fast enough.) |
| **Binary hash cache** | Remembers hashes between runs, keyed by volume, file ID, size and modification time. (*As built:* planned with SQLite.) |
| **xUnit** | Core tests run against real temp folders with junctions, hard links, locked files and long paths. |

### Toolchain
- The .NET 10 SDK is all that's needed (`winget install Microsoft.DotNet.SDK.10`); everything
  builds from the command line. Visual Studio is optional, for XAML debugging.

## 3. Screens and navigation

Left `NavigationView` (Windows Settings style), with a persistent scan status strip at the
bottom showing progress, Pause/Resume, Cancel and "scanned 5 min ago · Refresh".

1. **Dashboard.** Drive cards: name, label, file system, a capacity bar (used/free), and a
   Scan button. A "Potentially recoverable" panel lists itemised sources (Recycle Bin size,
   user temp folder, redundant duplicate copies once a duplicate scan has run), each with a
   button that acts on it. Quick lists show the top 10 largest files, folders and apps.
2. **Explorer.** A virtualized, sortable list (name, size + share bar, type, location,
   modified date), largest first. It has drill-down, a breadcrumb, multi-select, search and
   filters (name, type/category, location, min/max size). Items above a threshold (by
   default ≥1 GB or ≥5 % of the parent folder) get an accent highlight.
3. **Treemap.** Full-page interactive treemap of the same folder, sharing current folder and
   selection with Explorer. Hover shows a tooltip, click selects, Ctrl+click multi-selects,
   double-click drills in, and the breadcrumb and Back/Up navigate. A legend maps colours to
   categories. A docked side panel shows the selection and its Delete button. Explorer and
   Treemap can also be shown side-by-side.
4. **Duplicates.** Choose scope (drives/folders), min size and filters, then scan. Groups are
   sorted by recoverable bytes. Each group shows all copies with their locations and a
   **Keep / Delete** toggle per copy, with warnings inline.
5. **Apps.** Installed Win32 and Store apps with icon, publisher, size, install location and
   type badge, largest first, with Uninstall.
6. **Activity.** A log of every deletion and uninstall: what, where, size, result, error text.
   This is where "recovered" numbers come from.
7. **Settings.** Default deletion mode (Recycle Bin / permanent), large-file threshold,
   protected folders, cache management, "Restart as administrator".
   *As built:* "excluded paths" became **protected folders**. They are still scanned (so
   totals stay true), but SafetyPolicy blocks deleting them, anything in them, or any folder
   that contains them, and duplicate copies there are always kept. Settings are JSON in
   `%LOCALAPPDATA%\StorageCleaner\settings.json`, written atomically. An unreadable file
   falls back to defaults with a visible message. The recoverable panel's temp item offers
   only top-level temp items with nothing inside changed for N days (default 2).

## 4. Scanning engine

- **Enumeration:** direct `NtQueryDirectoryFile` with `FileIdFullDirectoryInformation`. One
  kernel call returns a whole batch of entries with name, attributes, **logical size**,
  **allocated size (size on disk)**, timestamps and **File ID**, with no per-file `stat`
  calls. That is roughly 2–4× faster than `Directory.EnumerateFiles` plus `FileInfo`.
- **Parallelism:** a bounded work queue of directories (degree ≈ CPU count on SSD/NVMe, 2 on
  HDDs, detected via the storage "seek penalty" IOCTL).
- **Reparse points:** a directory with `FILE_ATTRIBUTE_REPARSE_POINT` (junction, symlink,
  mount point) is **recorded but never descended into**. That removes loops (e.g.
  `Application Data` → `AppData\Roaming`) and double counting. Cloud placeholders (OneDrive
  "online-only") are flagged and counted at allocated size; they are **never opened**, since
  reading one triggers a download.
- **Hard links:** File IDs are tracked per volume so a hard-linked file is counted once
  (WinSxS is full of them).
- **Memory:** compact node objects (name, parent, sizes, ticks, attributes, child array),
  about 100 bytes per entry, so 3M files ≈ 300 MB. Extensions are interned.
- **Progress / pause / cancel:** workers update `Interlocked` counters, and the UI polls at
  10 Hz (no per-file UI marshalling, so the UI cannot freeze). Pause is a gate the workers
  wait on. Cancel is a `CancellationToken`. A cancelled scan keeps its partial results,
  clearly marked *incomplete*.
- **Access denied:** counted and listed ("37 folders could not be read, so sizes are a lower
  bound. Restart as administrator to include them").
- **Cache:** the tree is serialised to a compact binary file in
  `%LOCALAPPDATA%\StorageCleaner\cache` and reloaded on start with its timestamp shown.
- **Refresh:** after a deletion, or on request, only the affected subtree is rescanned, and
  size deltas propagate up to the ancestors.
- *Possible later stage:* reading the NTFS MFT directly (WizTree-style, admin only) scans a
  full drive in seconds. It is complex, so it is left for later; the normal scanner already reads a 1.3-million-file drive in about 12 s.

## 5. Treemap

- **Layout:** the squarified algorithm (Bruls, Huizing & van Wijk), which keeps rectangles
  close to square so they're easy to compare. Nested 3–4 levels deep with a folder header
  strip. Items smaller than ~4 px² are merged into one "N smaller items" tile, so a node
  with 200k tiny files costs nothing.
- **Rendering:** a Win2D `CanvasControl`. Layout is computed off the UI thread, then drawn
  in one pass. Tiles get category colours with subtle cushion-style gradient shading for
  depth, and the selection gets a thick accent outline. It redraws on resize and hover
  without relayout.
- **Hit testing:** laid-out rectangles are stored as a tree mirroring the layout, so a point
  lookup is O(depth).
- **Interaction:** tooltip (name, size, % of parent, path), select, multi-select, drill in
  and out with animated transitions, right-click menu (Open in Explorer / Delete / Show in
  list), and keyboard navigation.
- **Categories:** Video, Images, Audio, Archives & disk images, Documents, Code/dev,
  Executables & libraries, System, Other. The same colours are used app-wide.

## 6. Duplicate detection

A staged pipeline in which each stage only processes what survived the previous one, so
very little data is actually read:

1. **Candidates** come from the existing scan tree, so there is no second walk. Files below
   the minimum size (default 1 MB, adjustable) are excluded, as are reparse points, cloud
   placeholders and offline files.
2. **Group by exact byte size.** Singletons are dropped, which eliminates most files.
3. **Collapse hard links** (same volume + File ID). Those are one physical file, so deleting
   one frees nothing. They are never reported as duplicates.
4. **Partial hash:** SHA-256 of the size plus the first and last 64 KB (files up to 128 KB are
   hashed whole here). Regroup and drop singletons.
5. **Full hash:** a streamed SHA-256 with a 1 MB sequential-scan buffer. Reads are throttled
   by disk type: one file at a time on a hard disk (seek penalty), several on an SSD.
   Files are opened without following links and must still match the scan (size, date,
   File ID); otherwise they are reported as changed and left out.
6. **Hash cache:** a small binary file (`%LOCALAPPDATA%\StorageCleaner\hashes.bin`) maps
   (volume serial, File ID, size, last-write time) → hashes, so a file that hasn't changed is
   never hashed twice, including across app runs. A cached hash is only used after checking
   (metadata only) that the file on disk still matches the scan.

**Keep recommendation** (a suggestion only, which you can change). It prefers a copy in
Documents, Pictures, Videos or Music over Downloads, Desktop or temp folders. It prefers
names without `(1)`, `- Copy` or `copy of`, then the shorter path, then the oldest creation
time. If **any** copy is inside Program Files, an app's install location, AppData or a
system area, the group is flagged ⚠ and the recommendation is to keep all copies (apps
expect their files where they are).

**Safety invariants:** nothing is ever pre-selected for deletion automatically. You must
explicitly apply the recommendation or tick the copies yourself. The UI disables Delete when
a group would have zero kept copies, and `DeletionService` independently re-checks the
invariant. Right before deleting, the kept copy is re-verified (it still exists, with the
same size and last-write time), and if it has changed, that group is skipped and reported.

## 7. Deletion and uninstallation (Windows mechanisms)

### One workflow for everything
Every view builds a `DeletionPlan` (items + source + sizes + safety flags) and hands it to the
same **confirmation dialog**. The dialog lists each item with its full path, size and type,
plus the total, the mode (Recycle Bin / permanent) and any warnings. Warnings need an extra
"I understand" tick. Blocked items cannot be added at all.

### Files and folders
- **Recycle Bin (default):** Shell `IFileOperation` with `FOFX_RECYCLEONDELETE`. An
  `IFileOperationProgressSink` gives a **per-item HRESULT**, so success and failure are known
  item by item. Honesty note: moving to the Recycle Bin does **not** free space until it's
  emptied. The app reports it as "Moved to Recycle Bin (X GB, freed once emptied)" and offers
  "Empty Recycle Bin" (`SHEmptyRecycleBin`) as a separate, confirmed step.
- **Permanent:** our own `SafeTreeDeleter` using `\\?\` long paths, `DeleteFileW` and
  `RemoveDirectoryW`, depth-first. It **never follows reparse points**: a junction or symlink
  inside a folder is removed as a link, and its target is untouched. Read-only attributes are
  cleared when needed.
- **Re-validation at execution time:** the path still exists, its size and timestamp match
  the plan, its final path (`GetFinalPathNameByHandle`) hasn't been redirected, and
  `SafetyPolicy` is re-applied. Anything that has changed is skipped and reported.
- **Locked files:** sharing violations are diagnosed with the **Restart Manager** API, which
  names the process holding the file ("in use by Teams.exe"). Options are Retry, or Delete at
  next reboot (`MoveFileEx` + `MOVEFILE_DELAY_UNTIL_REBOOT`, admin), which is reported as
  *pending*, not recovered.
- **Permissions:** the app runs as a normal user. Access-denied items are reported with the
  reason and a "Restart as administrator" option (`ShellExecute` `runas`). The app never
  takes ownership or rewrites ACLs.
- **Result:** a per-item outcome (deleted / recycled / pending reboot / failed + reason).
  "Space recovered" = the sum of items **verified gone** from disk, cross-checked against the
  drive's free-space delta. Failures are always listed and never silently skipped.

### Safety policy
- **Blocked:** `C:\Windows`, `System Volume Information`, `$Recycle.Bin` internals, boot
  files, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`, `WindowsApps`, drive roots, and the
  app's own folder. The app explains the right tool instead, e.g. hibernation →
  `powercfg /h off`, WinSxS → DISM / Disk Cleanup.
- **Warning:** Program Files (x86), ProgramData, `AppData`, any registered app's install
  location, the user-profile root, and folders containing executables or DLLs.
- **Normal:** everything else.

### Applications
- **Sources:**
  - **Win32 apps:** the registry `Uninstall` keys (HKLM 64-bit, HKLM WOW6432Node, HKCU), with
    DisplayName, Publisher, InstallLocation, EstimatedSize, DisplayIcon, UninstallString,
    `WindowsInstaller`, `SystemComponent`, `ParentKeyName`.
  - **Store/MSIX apps:** `PackageManager.FindPackagesForUser`.
- **Size:** the measured install folder when known, otherwise the publisher-reported
  EstimatedSize. Each figure is labelled "measured" or "reported".
- **Classification:** Store apps with `SignatureKind.System` or the non-removable flag,
  registry entries with `SystemComponent=1`, updates/hotfixes and frameworks are shown as
  **Windows components** (no uninstall button). Shared runtimes (VC++ redistributables, .NET,
  WebView2) carry an "other apps may depend on this" warning, and driver packages (DPInst/DIFx
  uninstallers) a device-driver warning; both need an extra confirmation tick.
- **Caution roots:** the registered install folders of all listed apps are given to
  SafetyPolicy as a replaceable set (`SetApplicationRoots`), so deleting inside them is
  flagged "uninstall instead" and uninstalled apps drop out of the set on the next reload.
- **Uninstall:**
  - **MSI** (`WindowsInstaller=1`): `msiexec /x {ProductCode}`, awaited, with exit codes
    interpreted (0 ok, 1605 not installed, 1602 cancelled, 3010 ok + reboot needed).
  - **Other Win32 apps:** the registered `UninstallString` via `ShellExecuteEx` (UAC handled by
    Windows), and the app waits on the process handle. Many uninstallers hand off to a child
    process and exit, so the app also waits for the uninstaller's descendant processes (found
    via a Toolhelp process snapshot, ignoring processes that predate it), then a short settle
    time, and then checks the registry entry. The wait has a timeout, and the user can stop
    waiting; neither kills the uninstaller nor claims success.
  - **Store apps:** `PackageManager.RemovePackageAsync`, awaited, with progress.
- **Verification:** the app is re-queried afterwards. If it is still registered, the app
  reports "uninstaller finished but the app is still installed" rather than claiming success.
  Freed space is measured, never assumed.
- **App folders are never deleted directly.**

## 8. Build stages (each ends with tests + a run of the real app)

| Stage | Delivers |
|---|---|
| **1. Foundation** | Solution, Core scanner (enumerator, parallel scan, pause/cancel/progress, reparse and hard-link handling), SafetyPolicy, tests. App shell with navigation, Dashboard drive cards, working scan with live progress. |
| **2. Explorer** | Virtualized sortable list, drill-down, breadcrumb, search/filters, highlighting, scan cache + refresh. |
| **3. Deletion system** | DeletionPlan, confirmation dialog, Recycle Bin + permanent deletion, locked-file diagnosis, re-validation, results dialog, tree update, Activity log. Wired into Explorer. |
| **4. Treemap** | Win2D squarified treemap, hover/select/drill/breadcrumb, legend, delete via DeletionService, synced with Explorer. |
| **5. Duplicates** | Staged hash pipeline, SQLite cache, groups UI, keep recommendation, invariant enforcement. |
| **6. Apps** | Win32 + MSIX listing, icons, sizes, classification, uninstall with verification. |
| **7. Polish** | Dashboard recoverable-space panel, elevation flow, settings, README with build/run instructions. |

**Test safety:** every deletion test runs only inside a throw-away sandbox folder under the
temp directory; tests never touch real user files. Fixtures cover
junction loops, symlinks, hard links, locked files (handle held open), read-only files,
long paths (>260 chars), Unicode names, and access-denied folders.
