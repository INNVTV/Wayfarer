<p align="center">
  <img src="assets/wayfarer-256.png" width="112" alt="Wayfarer icon: a longship under sail">
</p>

<h1 align="center">Wayfarer</h1>

<p align="center">
  <b>Azure Blob Storage, as a folder on your desktop.</b><br>
  The OneDrive experience, on your own storage account.
</p>

<p align="center">
  <img src="docs/images/rule.svg" width="100%" height="17" alt=""><br>
  <a href="../../releases/latest"><b>Download the installer</b></a>
  &nbsp;·&nbsp; Windows 10 and 11<br>
  <img src="docs/images/rule.svg" width="100%" height="17" alt="">
</p>

## What it does

<p align="center">
  <img src="docs/images/folder-to-cloud.svg" width="320" alt="A folder with the Wayfarer icon, with arrows going to and from a cloud">
</p>

Wayfarer links a folder on your Windows PC to a container in Azure Blob Storage and keeps the two
the same. Open, save, rename and delete files in File Explorer the way you always do, and the
container follows within seconds. Changes made in the container, by another PC or another tool,
arrive on your PC within about 30 seconds.

<p align="center">
  <img src="docs/images/main-dark.png" width="820" alt="The Wayfarer window in dark mode with three synced folders">
</p>

It gives a blob container everything you expect from a synced folder: status icons in File
Explorer, online-only files that download when you open them, Free up space, and a tray icon that
shows what is happening. The difference is where the files live: in a storage account you own and
control, as ordinary blobs any Azure tool can read. A container far bigger than your disk still
fits on your desktop.

Wayfarer talks to Azure Blob Storage only, using a storage account name and key. There is no
service in between and no account to create.

## Features

### Files that take no space until you open them

Files can be online-only: they show in File Explorer with their real name and size, and download
the moment you open them. It works through the same Windows feature OneDrive uses, so the
right-click menu in File Explorer has the entries you already know:

- **Always keep on this device** downloads a file or folder and keeps it on your PC. On a folder it
  also covers files that arrive there later.
- **Free up space** turns it back into an online-only file. The file stays in the container, and a
  file with changes that are not uploaded yet is never freed.

The Wayfarer window has **Keep all on this PC** and **Free up space** buttons that do the same for a
whole synced folder. Folders set to keep everything on the PC are ordinary folders and do not show
these entries.

### A different storage account for every folder

Each folder has its own account name, key, container and optional subfolder inside the container.
Sync a work folder to one account and a personal archive to another, side by side.

<p align="center">
  <img src="docs/images/add-folder.png" width="520" alt="The Add a folder dialog">
</p>

### Careful with your data

- **Edits in two places are both kept.** If a file changes on your PC and in the container before
  they sync, Wayfarer keeps both and names one a conflict copy.
- **Uploads never overwrite a newer version** in the container. Every write checks the version it
  is replacing.
- **A suddenly empty side is never mirrored without asking.** If many files vanish at once,
  Wayfarer stops and asks before deleting anything.
- **Removing a folder from Wayfarer, or uninstalling, never deletes anything from the container.**

### Keys stay encrypted

Account keys are encrypted with Windows data protection for your Windows account before they are
saved. They are never written as plain text, never logged, and only travel to Azure over HTTPS.

### Everything at a glance from the taskbar

Right-click the Wayfarer icon in the notification area for a small panel with every folder, what
is happening now, recent activity and the main actions. A left click opens the full window. The icon itself carries a badge when
Wayfarer is syncing, paused, waiting for you or has a problem.

<p align="center">
  <img src="docs/images/flyout.png" width="440" alt="The panel that opens from the notification area icon">
</p>

<p align="center">
  <img src="docs/images/tray-states.png" width="560" alt="The tray icon when up to date, syncing, paused, needing attention and with a problem">
</p>

### Stays out of the way

Wayfarer starts when you sign in and sits in the notification area. It uses no drivers and no
shell extensions, and it refuses folders that OneDrive, Mountain Duck or another sync app already
manages, so it does not interfere with them.

## What people use it for

- **A working folder backed by cheap storage.** Keep a large project archive in Blob Storage and
  only the files you are using on the laptop's disk.
- **The same folder on several PCs.** Point each PC at the same container and they stay in step.
- **Getting files to and from cloud workloads.** Drop files into a folder and they are in the
  container your Azure Functions, data pipelines or websites read from, and their output appears
  back in the folder.
- **Per-client or per-project storage.** One folder per storage account keeps data and billing
  separate.
- **An off-site copy.** Anything saved in the folder is in Azure seconds later.

## Install

1. Download `WayfarerSetup-<version>.exe` from the [Releases](../../releases/latest) page.
2. Run it. It installs for your user only and needs no administrator rights.
3. The installer is not code-signed, so Windows SmartScreen may ask for confirmation. Choose
   **More info**, then **Run anyway**.

Requires Windows 10 version 2004 or later, or Windows 11, 64-bit.

## Set up a folder

1. Open Wayfarer from the Start menu or its icon in the notification area.
2. Choose **Add a folder** and pick the folder on your PC.
3. Enter the storage account name, the container and the account key. In the Azure portal the key
   is under the storage account's **Access keys**.
4. Choose whether files may be online-only or everything is always kept on the PC.

Wayfarer syncs right away and keeps syncing. If the folder and the container both already hold
files, they are merged, and nothing is deleted on the first sync.

## Good to know

- **Empty folders.** Blob Storage has no real folders; a folder exists there only through the files
  inside it. Wayfarer writes a tiny zero-byte marker blob only for a folder that is empty, and removes
  it again once the folder has a file. Existing containers sync as they are, and markers written by
  other tools are left alone.
- **Account keys are powerful.** A storage account key gives full access to the whole account.
  Consider a storage account used only for the folders you sync.
- **Another PC.** Keys are tied to your Windows account on one PC. Enter the key again when you
  set Wayfarer up elsewhere.
- **Names Windows cannot store.** Blobs whose names are not valid Windows file names are skipped
  and listed as notes.

## How it works

Wayfarer compares three things for every file: what is on the PC, what is in the container, and
what both looked like after the last sync. That tells it which side changed, so it knows what to
upload, what to download and when both changed. The design is described in
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Build from source

Requires the .NET 10 SDK on Windows.

```
dotnet test tests/Wayfarer.Core.Tests
dotnet test tests/Wayfarer.Windows.Tests
dotnet publish src/Wayfarer.App -c Release -r win-x64 --self-contained -o publish
```

The installer is built with Inno Setup from `installer/Wayfarer.iss`. Every push runs the tests on
Linux and Windows, builds the installer, and installs, runs and uninstalls it.

## Credits

Wayfarer is made by [INNVTV](https://github.com/INNVTV).

## Licence

[MIT](LICENSE)
