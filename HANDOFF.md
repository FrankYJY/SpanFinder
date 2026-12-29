# SPAN Finder Remote Workflow — Handoff

Snapshot date: **2026-11-28** (remote workflow); latest changes **2026-12-29**
Repo: `D:\y00862722\SpanFinder`
Branch: `main`
Fork: `https://github.com/FrankYJY/SpanFinder.git`

## Read this first

The base remote-workflow snapshot was committed and pushed to the fork's
`origin/main` (base commit `79cc75a`; latest feature commit `e0d6182`, 2026-12-29). On the
target machine use GitHub as the source of truth:

```powershell
git clone https://github.com/FrankYJY/SpanFinder.git
cd SpanFinder
git status
git log --oneline -3
Get-Content HANDOFF.md
Get-ChildItem handoff-memory
```

If the target directory already exists, run `git fetch origin` and fast-forward
`main`. Do not clone the upstream LumiBearStudio repository unless you
intentionally want the unmodified baseline.

A local archive (`D:\y00862722\SpanFinder-handoff-2026-11-28.tar.gz`) also
exists on the source machine, but it is only a backup; the user cannot copy
local files between machines, so GitHub is the handoff channel.

`handoff-memory/` contains portable copies of the Claude memory entries
(project goal, autonomy preference, build/test harness, transfer warning).
Adapt absolute paths when importing them on the target machine.

`REMOTE_WORKFLOW_ROADMAP.md` is the tracked roadmap; the older
`docs/remote-workflow-roadmap.md` is local-only because `docs/` is gitignored.

Do not run `git clean -fd` or `git checkout -- .` before confirming the
untracked remote-workflow files are present.

## Latest changes (2026-12-10, commit `239604b`)

- **Remote panes no longer disappear after a transfer completion refresh.**
  `RefreshCurrentFolderAsync` used `Directory.Exists` for every Miller column;
  remote `sftp://` / `ftp://` paths always failed that check, so the completion
  callback removed all remote columns. This was most visible when clearing the
  transfer records. Remote paths are now treated as existing and `ReloadAsync`
  reports real failures inside the column instead of collapsing the pane.
- **The file-operation / transfer panel can be minimized.** Both section
  headers have a minimize button; the collapsed bar shows the number of
  transfers and operations and expands on click. The panel returns to the
  expanded state after it becomes empty.
- **The sidebar can be collapsed** to a 36px rail with an expand button via the
  chevron next to Settings. Collapsed state and width persist through
  `SettingsService` (`SidebarCollapsed`, `SidebarWidth`), migrating the old
  `CustomSidebarWidth` ApplicationData value once.
- **The Support section now states that its links go to the original author**
  (LumiBear Studio), not to this fork, so donations are not mistaken as
  funding fork-specific work.
- Verified on this machine: app build 0 errors; 971 tests passed, 12 skipped;
  unpackaged smoke test confirmed sidebar collapse/expand, persistence, and the
  localized support notice.

## Connection migration & bookmarks (2026-12-11)

### Data model and persistence
- `Models/ConnectionGroup.cs`: hierarchical connection folders.
- `Models/LocationBookmark.cs`: host-scoped local/remote path pairs, tags,
  ordering, sync-browsing flag and open mode. `ConnectionId == null` means a
  global bookmark; `RemotePath` is stored as a full URI.
- `ConnectionInfo` gains `GroupId`, `Tags`, `Notes`, `DefaultLocalPath`,
  `DefaultRemotePath`, `SortOrder` (backward compatible JSON).
- `ConnectionManagerService` now loads/saves:
  - `%LOCALAPPDATA%\Span\connections.json`
  - `connection-groups.json`
  - `bookmarks.json`
  - `credentials.dat` (DPAPI, unchanged)
  All use atomic temp-file writes; groups/bookmarks also get `.bak` recovery.
  Removing a connection removes its bookmarks.

### Import/export
- `Services/ConnectionTransfer/` implements `IConnectionFormatAdapter` and
  `ConnectionTransferService` (selection, conflict policy, group-path mapping,
  bookmark remapping, credential override).
- Adapters:
  - **SPAN `.spanx`**: ZIP package; optional AES-256-GCM/PBKDF2-encrypted
    payload; includes selected connections, groups paths, bookmarks, optional
    passwords.
  - **Xftp**: import `.xts` (ZIP), `.xfp`, or a Sessions folder; export a
    selected `.xts` of `.xfp` files. Xftp passwords are not extracted.
  - **MobaXterm** `.mxtsessions` / INI; passwords omitted on export.
  - **FileZilla** Site Manager XML (Base64 passwords supported).
  - **WinSCP** INI; passwords not imported/exported.
  - **PuTTY** `.reg`; OpenSSH `config`.
  - **CSV** generic import/export with optional password column.
  - **SecureCRT / mRemoteNG**: best-effort XML import only (their proprietary
    export schemas are not reproduced).
- Passwords from other clients are usually machine-bound or encrypted and are
  reported as warnings, not silently dropped. The import dialog offers a
  "apply password to all" batch field. Native packages can carry encrypted
  passwords; they are re-encrypted with DPAPI on import.
- The import dialog can **scan this PC** for installed Xftp, MobaXterm,
  FileZilla, WinSCP, PuTTY (registry export), mRemoteNG and OpenSSH sources.
  Native packages record the source user profile and remap local paths under
  it to the current machine on import.

### UI
- Settings → **Connections & Migration**: import, export, and bookmark-manager
  entry points.
- **Bookmark Manager** is a separate `Window`, not a ContentDialog, so it can
  host the edit dialog. Filter by connection, search, multi-select, edit/delete,
  open; groups appear as `Group / Connection` labels.
- Main toolbar adds two context buttons when a remote connection is active:
  - host bookmark manager (opens the manager filtered to that connection);
  - bookmark/unbookmark the current folder (pairs with the opposite pane's
    local folder when available).
- Sidebar adds a collapsible Bookmarks section and a "Manage bookmarks" button;
  controlled by `SidebarShowBookmarks`.

### Tests / verification
- `Span.Tests/Services/ConnectionTransferAdapterTests.cs` covers 8 adapter
  round-trips (Xftp, MobaXterm, FileZilla, WinSCP, CSV, SPAN encrypted package,
  PuTTY). Total suite: 979 passed, 12 skipped.
- Unpackaged smoke test: seeded demo connection/bookmarks; verified the sidebar
  section, Bookmark Manager window, nested edit dialog, Settings Connections
  section, import dialog, and export dialog.

### Known limitations
- Xftp bookmark INI keys are not officially documented; the importer uses a
  tolerant `Bookmark*` section heuristic. Validate with a real `.xfp` sample.
- Xftp/MobaXterm export templates are round-trip-tested against our own parsers,
  not against the real applications. Check with a disposable profile.
- SecureCRT and mRemoteNG export are not supported (import only).
- Connection groups are created by import/export, and the connection dialog now
  accepts a group path (`Production/Web`) for new/edit connections. There is no
  standalone group-management UI yet.

### Follow-up fixes (2026-12-11)
- **Chinese Xftp names**: legacy `.xfp`/`.xts` files can be ANSI/GBK. The text
  decoder now scores UTF-8/GB18030/GBK/Big5/etc. instead of blindly using the
  OS ANSI codepage (an English Windows install previously produced `?` for
  Chinese names). ZIP entry names recover CP437 → GB18030 when needed. Added
  regression tests with GBK bytes decoded under a simulated CP1252 system.
- **No auto-open of the first item**: `NavigateTo` no longer opens the first
  child after loading, and `NavigateToPath` clears an initial auto-selection in
  the final column. List view no longer selects the first row on load.
- **Collapsed sidebar**: the expand button is now bottom-aligned with the
  sidebar footer instead of floating at the top of the 36px rail.

### Navigation model — implemented (2026-12-11)
The Miller view now has an explicit per-pane **RootPath**:
- Columns are built from RootPath to CurrentPath. Sidebar/favorite folder opening
  roots the view at that folder; remote connections root at the connection's
  configured RemotePath.
- Address-bar navigation keeps the current root when the target is inside it;
  otherwise it re-roots to the target's drive root (local) or connection default
  (remote).
- **Up stops at RootPath**; **Alt+Up** (and the root menu) goes to the parent
  above the root.
- Right-click a folder → **Set as root for this view** or **Open in new tab
  rooted here**. The toolbar pin shows the active pane's root and offers
  go-to-root, go-above-root, use-current-folder-as-root, and reset-to-default.
- Bookmarks can be opened with **Open as this view's root** (`OpenAsRoot`).
- RootPath is persisted per tab (`TabStateDto.RootPath`), for the split right
  pane (`RightPaneRootPath`), and in workspaces. Existing sessions without a
  root fall back to the drive/connection default.
- Regression tests: `MillerRootHelperTests` (containment/parent/normalization)
  and a `TabStateDto` root JSON round-trip.

### Address-bar remote URLs & toolbar fixes (2026-12-29, commit `b6315c5`)
- **Typing `sftp://`, `ftp://`, `ftps://` in the address bar no longer falls
  through to Windows ShellExecute** (which showed "Get an app to open this
  sftp link / Microsoft Store"). `MainWindow.NavigationManager` now routes
  remote URLs to `NavigateToRemoteAddressAsync`:
  - reuses an active router connection for the URL prefix;
  - otherwise finds a matching saved connection (host/port/protocol/user or
    exact URI prefix), silently auto-connects with the stored credential, or
    falls back to the normal password/trust prompt;
  - otherwise opens the connection dialog **prefilled as a new connection**
    (`ShowConnectionDialog(prefilled, prefilledNew: true)`), not in edit mode;
  - invalid `sftp://`-style URLs show a localized toast
    (`AddressBar_InvalidRemoteUrl`); non-remote schemes like `https://` keep the
    previous shell-delegation behavior.
- **Sequential remote column loading**: `NavigateToRemoteHierarchyAsync` loads
  columns one at a time. Loading several FTP columns concurrently on one client
  produced `No connection to the server exists` / NullReference errors when a
  deep URL was opened in-app.
- **Address-bar focus fix**: after entering edit mode from a click or Ctrl+L,
  focus could remain on the file list, so Ctrl+A/Ctrl+V/Enter went to file
  operations instead of the address text box. `AddressBarControl` now uses
  `FocusManager.TryFocusAsync` plus a layout-delay retry.
- **Toolbar responsiveness**: at 150% DPI / 1440px (≈960 DIP) the new root and
  bookmark toolbar buttons squeezed the address bar to ~55 DIP. The root chip
  text hides below 1200 DIP and the search box narrows below 1050 DIP, keeping
  the address bar usable (~180+ DIP).
- Verified on a local mini FTP server: new URL opens prefilled dialog and
  connects; saved URL from Home auto-connects with stored credential and loads
  two columns; already-connected URL reuses the connection and loads three
  columns without reconnecting; malformed `sftp://` shows toast; `sftp://` URL
  opens prefilled SFTP dialog with the exact path. Full suite: 987 passed, 12
  skipped, 0 failed.

### Transfer reliability & scan progress (2026-12-29, commit `e0d6182`)
- **Large-folder scan progress/cancel**: `RemoteTransferQueueService.ActiveScans`
  exposes `TransferScanProgress` rows (files, folders, bytes, current path)
  while folder expansion runs, before jobs are added to the queue. The transfer
  panel shows a scanning row with a Cancel button (`Transfer_Scanning`,
  `Transfer_ScanSummary`, `Transfer_ScanCancel`). Cancel aborts only that
  batch's scan and enqueues nothing. Destination directories created eagerly
  during planning are removed on cancel/failure (empty directories only,
  deepest-first; `RemoteTransferBatch.NewlyCreatedDirectories`).
- **Conflict prompt queue**: multiple batches detecting conflicts used to
  race for the single WinUI ContentDialog, and the second got a silent Cancel.
  `MainWindow` now serializes `PromptTransferConflictAsync` with a FIFO
  `SemaphoreSlim`, and waits for unrelated dialogs to close before prompting.
- **Automatic retries setting**: Settings → Tools now exposes Automatic retries
  (0–5, default 2; `MaxRemoteTransferAutoRetries`), used by the transfer
  queue's transient-error retry loop.
- **Interaction fixes found during smoke testing**:
  - Clicking the first item of a freshly created Miller column was swallowed by
    `SuppressInitialSelection`; pointer selection now clears the flag
    (including handled-event PointerPressed and left-button check).
  - Remote-only Ctrl+C/Ctrl+X no longer clears the internal clipboard when the
    OS StorageItems clipboard write cannot represent remote paths.
  - Pasting with a selected remote folder in Miller mode now targets that
    folder instead of its parent column.
  - Address-bar edit focus retries across frames (`FocusEditTextBoxAsync`
    loop), fixing click/Ctrl+L where the text box was not materialized yet.
- Smoke-tested with local mini FTP: remote folder Ctrl+C → navigate → Ctrl+V,
  scanning row appeared ("正在扫描… 21 个文件 · 8 个文件夹"), cancel removed the
  panel and left the destination folder empty. Tests: 987 passed, 12 skipped,
  0 failed.

## What is implemented

### Remote open / Direct Edit
- `Services/RemoteFileOpenService.cs`
  - Downloads remote files to stable per-URI temp paths.
  - Watches local saves (1.5s debounce), SHA-256 no-change detection.
  - Auto-upload is atomic: upload to remote temp then rename.
  - Detects remote changes since download and raises a conflict event;
    MainWindow offers “Overwrite remote” / “Keep remote”.
  - Preserves remote chmod/ownership where possible.
- `Services/ShellService.cs`
  - Remote double-click downloads then ShellExecute; `sftp://` is never
    passed directly to Windows.
  - “Open with” supports remote files.
- Settings → Tools → “Upload remote edits on save”.

### Resumable transfer queue
- `Services/RemoteTransferQueueService.cs`
- `Services/RemoteTransferQueueService.Persistence.cs`
- `Services/RemoteTransferEngine.cs`
- `Services/TransferJob.cs`
- `Services/RemoteConnectionLock.cs`
- `Services/IResumableFileTransferProvider.cs`

Behavior:
- File-level jobs, folder expansion, pause/resume/cancel/retry, speed/ETA.
- `.spanpart` partial files; FTP REST/APPE, SFTP seek-based resume.
- Size verification; atomic remote replace; permissions/mtime preservation.
- Same-server jobs serialized; different servers parallel (configurable 1–8).
- Queue state persisted to `%LOCALAPPDATA%\Span\transfer-queue.json`.
  On restart unfinished jobs return as Paused.
- Restored jobs use saved credentials to auto-connect when possible.
- Two transient-network retries with resume.
- Replace deletions are deferred until transfer start, not queue registration.
- Remote temp part cleanup for failed/cancelled jobs.
- Per-file conflict prompts; “Apply to all” scoped to one batch.
- Connection locks are released while a conflict dialog is open.

### Remote transfer UI
- `Views/Controls/FileOperationProgressControl.xaml(.cs)`
- Bottom-right queue panel: pause/resume/cancel/retry per row, pause all,
  retry failed, clear, source→destination route summary.
- Bulk adds use `Helpers/RangeObservableCollection.cs` to avoid UI stalls.

### Multi-server interaction
- Split panes can be local, SFTP/FTP/FTPS, or two different servers.
- Right-click:
  - Copy to Other Pane
  - Move to Other Pane
  - Sync to Other Pane
  - Sync from Other Pane
- Drag/drop is remote-path aware; same server defaults to Move, cross-server
  or local↔remote defaults to Copy.
- Saved remote tabs and the right split pane auto-reconnect on startup when a
  saved connection/credential exists.
- `Services/FolderSyncService.cs`:
  - One-way to/from, two-way (newer wins), selectable file preview.
  - Mirror deletion is opt-in and runs only after all copies succeed.
  - Scan errors disable mirror deletion.
  - Empty directories are not pruned yet.
- `Views/Dialogs/SyncPreviewDialog.xaml(.cs)` and
  `ViewModels/SyncPreviewItem.cs` implement the per-file checkbox preview.
- `SettingsModeView` adds remote-edit auto-upload and transfer concurrency.
- Remote preview: `PreviewPanelViewModel` / `QuickLookViewModel` stage remote
  files to a read-only temp copy. Limit 64MB; unknown extensions up to 8MB.

### Connection security / FTPS
- `Models/ConnectionInfo.cs`
  - New `FtpsMode` (`Explicit`/`Implicit`), default Explicit.
  - `GetDefaultPort(protocol, mode)`: Explicit 21, Implicit 990.
- `Models/RemoteTrustChallenge.cs`
- `Services/RemoteTrustRequiredException.cs`
- `FtpProvider` / `SftpProvider`
  - Unknown/changed SFTP host key or FTPS certificate is rejected with a
    structured challenge.
  - MainWindow shows a fingerprint/subject confirmation; accepted trust is
    stored in the saved connection.
  - Editing a connection preserves trust fingerprints.
  - Auto-connect does not silently trust unknown identities.
  - Implicit FTPS uses `FtpEncryptionMode.Implicit`.
- `FtpProvider.DisposeAsync` has a 3s disconnect timeout to avoid hanging on a
  failed TLS handshake.

### Miller column width
- Parent columns auto-fit content; innermost column keeps at least the normal
  Miller width (`FontScaleService.Instance.MillerColumnWidth`).
- Normalization runs after column changes.

## Build / run

Prerequisite: .NET SDK 8.0.4xx (repo `global.json` pins 8.0.406) and Windows
App SDK/WinUI tooling.

```powershell
cd D:\y00862722\SpanFinder
dotnet build src\Span\Span\Span.csproj -c Debug -p:Platform=x64
dotnet test  src\Span\Span.Tests\Span.Tests.csproj -c Debug -p:Platform=x64
```

Unpackaged smoke run:

```powershell
Start-Process .\src\Span\Span\bin\x64\Debug\net8.0-windows10.0.19041.0\Span.exe
```

WinUI does not support `dotnet run`. Visual Studio: open `Span.sln`, choose
`Span (Package)` + x64 and F5.

Unpackaged runs have no MSIX identity; `SettingsService` now falls back to
`%LOCALAPPDATA%\Span\settings.json` instead of failing every LocalSettings
read/write. Packaged runs still use `ApplicationData.LocalSettings`.

Last verified on this machine:

- App build: 0 errors.
- Tests: 971 passed, 12 skipped, 0 failed.
- App smoke launch: main window appeared, no startup crash.

## Real remote-protocol tests

`src/Span/Span.Tests/Integration/RemoteProviderIntegrationTests.cs`

These tests are skipped unless environment variables are set. They cover:
connect + trust bootstrap, upload, resume upload, range download, full
download, atomic replace, mtime (best effort), and delete.

Environment variables and the server matrix are documented in:
- `src/Span/Span.Tests/Integration/README.md`
- `tools/remote-test-servers/README.md`

Local results already obtained:
- **SFTP**: OpenSSH localhost:2222, ed25519 key auth, base path
  `/C:/Users/Administrator/AppData/Local/Temp/span-sftp-root` — passed.
- **FTP**: `tools/remote-test-servers/mini_ftp.py` port 2121 — passed.
- **FTPS Explicit**: same server port 2122 with self-signed cert — passed.
- **FTPS Implicit**: connect reached the server, but the local harness did not
  complete the data-channel TLS scenario (test hung). Needs a real implicit
  FTPS server and investigation. Do not mark implicit full transfer verified.

`tools/remote-test-servers/mini_ftp.py` is dependency-free, localhost-only and
supports passive mode, LIST, SIZE/MDTM/MFMT, REST/APPE, explicit and implicit
TLS. Generate a cert with Git's openssl or use any disposable test cert.

## Conflict semantics (important)

A conflict is a same-named item already existing at the destination:
- file vs file, folder vs folder, file vs folder, folder vs file.

Remote queue operations:
- Planning checks every source item; folder conflicts recurse into the subtree.
- User chooses Replace / Skip / KeepBoth per file/folder.
- Replace replaces a file or the destination folder subtree; deletion is
  deferred to transfer start.
- Skip leaves the destination untouched and does not delete a move source.
- KeepBoth creates a unique `name (1)` / unique folder.
- “Apply to all” affects the rest of that batch; otherwise ask each time.
- Cancel aborts the whole queue registration (no half-enqueued batch).
- Retried/restored jobs use their already-resolved destination; they do not
  prompt again.
- Duplicate destinations within one batch are renamed automatically.

Pure local copy/move still uses the old single conflict dialog; per-file
prompts currently apply only to operations routed through the remote queue.
Sync does not use the conflict dialog; it uses the diff plan and preview:
- missing → copy; identical → skip; newer → copy; one-way destination-newer →
  skip; two-way destination-newer → copy back; mirror extras deleted only after
  successful copies.

Direct Edit external-change conflict is separate: saving a locally edited
remote file prompts Overwrite remote / Keep remote.

## Known gaps / next steps

1. **Real external server matrix**: OpenSSH, Synology/Bitvise SFTP, FTP
   (passive/REST), FTPS Explicit and Implicit with CA and self-signed certs.
   Verify unicode names, permissions, mtime, host-key changes, large-file
   resume, and failure recovery.
2. **FTPS implicit data path**: local harness hung after connect; verify against
   a real server. Check FluentFTP implicit data-channel protection and
   certificate validation.
3. **Host-key change UI on live connections**: provider raises the structured
   exception; queue/auto paths currently fail without a prompt. Add a global
   re-trust flow.
4. **Per-file conflicts for pure local copy/move**: still one dialog for all.
5. **Mirror empty-directory pruning** and two-way mirror deletion are not done.
6. **Bandwidth limiting**, folder-level queue scan progress/cancel, queue
   history screen, server colors/health, remote folder polling.
7. **Large folders**: queue expansion still builds all jobs before adding them;
   candidate for background planning/progress.
8. **Time zones**: sync compares remote listing times to local UTC; add a
   server timezone offset setting.

## Machine-specific notes (do not assume on the target machine)

- This machine used a temporary .NET 8.0.406 SDK at `%TEMP%\dotnet-sdk`.
- Local test servers were run from `%TEMP%\span-ftp-test` and
  `%TEMP%\span-sshd-test`; all test server processes were stopped.
- A Windows OpenSSH Server optional capability was installed during local SFTP
  testing. It reports `Installed`, but the sshd service was not registered; the
  system component was not removed (removal was blocked). This is unrelated to
  the repository. Remove it via Windows Settings → Apps → Optional features if
  undesired.
- `docs/` is gitignored. The tracked roadmap lives at
  `REMOTE_WORKFLOW_ROADMAP.md`.
- The handoff work was committed and pushed to `origin/main` (commit `79cc75a`) on 2026-11-28.

## Suggested first actions for the next agent

1. Confirm all untracked files from `git status` were transferred.
2. Build and run tests with the commands above.
3. Launch the unpackaged exe and smoke-test startup.
4. Re-run the local FTP/FTPS harness and SFTP test if endpoints are available.
5. Read the “Known gaps” list and continue with real-server validation first,
   then FTPS implicit, then local per-file conflicts/broadcast re-trust.
6. Keep `HANDOFF.md` updated as work progresses.
