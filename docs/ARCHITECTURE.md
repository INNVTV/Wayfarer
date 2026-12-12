# Wayfarer architecture

Wayfarer keeps local Windows folders in two-way, near-real-time sync with Azure Blob Storage
containers. Each folder ("pair") has its own storage account, key and container. In the default
mode a folder is a Windows Cloud Files sync root (the platform OneDrive uses), so files can be
online-only placeholders that download when opened, and Explorer shows status icons plus
"Always keep on this device" and "Free up space".

## Goals and limits

- Windows 10 2004+ and Windows 11, x64. Online-only files need an NTFS drive.
- Azure Blob Storage only, authenticated with account name + account key.
- Starts at sign-in, lives in the notification area, installs per user without admin rights.
- Coexists with OneDrive, Mountain Duck and other sync apps: no drivers, no shell extensions, no
  global hooks. Each folder gets its own sync root ID `Wayfarer!<user SID>!<pair id>`. A folder
  that is inside (or contains) another sync root, a network or virtual drive, or a system folder
  is refused (`FolderChecks`).

## Projects

```
src/Wayfarer.Core      net10.0, platform-neutral, tested on Linux and Windows
  Remote/              IRemoteStore, AzureBlobRemoteStore (Azure.Storage.Blobs, shared key), InMemoryRemoteStore
  State/               SqliteStateStore: the "base" snapshot per pair (path, ETag, size, local mtime)
  Local/               ILocalReplica, PlainLocalReplica (full-copy mode)
  Sync/                SyncEngine (one reconcile pass), SyncPairRunner (watcher + polling loop)
  Config/              AppConfig / ConfigStore (JSON in %LOCALAPPDATA%\Wayfarer), validation
src/Wayfarer.Windows   net10.0-windows
  CloudFiles/          Cf (cldapi wrappers via CsWin32), SyncRoots (registration), SyncRootConnection
                       (FETCH_DATA callback: download on open), CloudFilesReplica (placeholders, pin, free up space)
  DpapiProtector       account keys encrypted for the current Windows user
  AutoStart            HKCU Run entry
  FolderChecks         refuses folders that would clash with Windows or other sync apps
  WayfarerService      owns config and all running pairs; the UI is a thin shell over it
src/Wayfarer.App       WPF tray app (Wayfarer.exe): status, add/edit/remove folders, pause, pin, activity log
installer/             Inno Setup script, per-user install
tests/                 Core tests (in-memory + Azurite emulator), Windows Cloud Files tests (real cfapi)
```

## Sync model

Each pair keeps a **base** snapshot: the last state both sides agreed on. A pass scans the local
folder, lists the container (or reuses the cached listing when only local files changed), and
compares local / remote / base for every path:

| Local       | Remote      | Action                                                        |
|-------------|-------------|---------------------------------------------------------------|
| new/changed | unchanged   | upload, conditional on the base ETag                          |
| unchanged   | new/changed | download, or create/update an online-only placeholder         |
| changed     | changed     | same content (MD5) -> accept; otherwise keep both (conflict copy) |
| deleted     | unchanged   | delete blob, conditional on the base ETag                     |
| deleted     | changed     | download again (an edit wins over a delete)                   |
| unchanged   | deleted     | delete local                                                  |
| changed     | deleted     | upload again (an edit wins over a delete)                     |

- Local change detection is size + last-write time against the base. Hydrating or freeing a
  placeholder changes neither, so it is not mistaken for an edit.
- Every upload and delete carries an ETag precondition, so a stale view of the container can never
  overwrite newer data. A failed precondition marks the listing stale and the pass is repeated.
- Conflicts keep both versions: the local file is renamed `name (conflict PC yyyy-MM-dd HHmmss).ext`
  and uploaded, the container version takes the original name.
- First sync of a non-empty folder with a non-empty container is a merge. Nothing is deleted.
- Safety stop: if one side suddenly has no files while five or more were synced before, the pair
  stops and asks whether to delete or restore.
- Folders are blob-name prefixes. A folder with content needs nothing else. Only an empty folder gets a
  zero-byte marker blob (metadata `hdi_isfolder=true`, `wayfarer_folder=1`), which Wayfarer removes once
  the folder has content and writes again if the folder is emptied. Markers without `wayfarer_folder`
  (other tools) are never removed. A folder is deleted locally when it was synced before, is gone from
  the container (no blobs beneath it, no marker) and is empty here.
- The original file time travels in blob metadata `wayfarer_mtime`; content type is set from the extension.
- Blob names Windows cannot store, and names that differ only by case, are left in the container and reported.
- Temporary files (`~$*`, `*.tmp`, `.~lock.*`, `desktop.ini`, ...) are never synced.

Passes are triggered by startup, local file-system events (debounced 1.5 s), remote polling
(30 s by default; Blob Storage has no push channel without Event Grid) and "Sync now".

## Cloud Files specifics

- A file that exists only in the container becomes a placeholder: name, size and time on disk,
  no data. Its identity is `blob path + ETag`, so opening it downloads exactly that version.
- `SyncRootConnection` answers FETCH_DATA by streaming the blob range into the placeholder in
  4 KB-aligned chunks. If the blob changed meanwhile, the open fails cleanly and a sync is triggered.
- After an upload the file is converted to an in-sync placeholder (green check in Explorer).
- A remote change to an online-only file only updates the placeholder. A remote change to a
  downloaded file downloads the new version.
- Moving or renaming an online-only file is done as a server-side copy; nothing is downloaded.
- Pinned files ("Always keep on this device") are downloaded in the background, including files
  that arrive later in a pinned folder. "Free up space" releases the data only for files that are
  confirmed in the container, then resets the pin state so the file can be opened again normally.
- Removing a pair (or uninstalling) reverts downloaded files to ordinary files, removes
  online-only stand-ins and unregisters the sync root. The container is never touched.

## Secrets

Account keys are encrypted with DPAPI (current user) and stored in `config.json`. They decrypt
only for the same Windows user on the same PC; on another PC the key is entered again.

## Build and test

```
dotnet test tests/Wayfarer.Core.Tests                 # any OS; set WAYFARER_AZURITE=1 with Azurite running
dotnet test tests/Wayfarer.Windows.Tests              # Windows only, uses the real Cloud Files API
dotnet publish src/Wayfarer.App -c Release -r win-x64 --self-contained -o publish
iscc installer\Wayfarer.iss                           # -> artifacts\WayfarerSetup-<version>.exe
```

GitHub Actions runs all of this on every push, installs the result on a Windows runner, starts
it, takes screenshots and uninstalls it. A push to `main` also publishes the installer as a release.
