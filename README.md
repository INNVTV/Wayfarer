# Wayfarer

Wayfarer keeps folders on your Windows PC in sync with Azure Blob Storage containers, in real time
and in both directions. Each folder can use a different storage account. It works like any other
folder: save, rename, move and delete as usual.

- **Saves disk space.** Files can be online-only and download when you open them. In File Explorer,
  right-click a file or folder for *Always keep on this device* or *Free up space*.
- **Several accounts.** Every folder has its own account name, key and container.
- **Safe.** Edits made in two places are both kept (a conflict copy), uploads never overwrite a
  newer version in the container, and a suddenly empty side is never mirrored without asking.
- **Stays out of the way.** Starts when you sign in and sits in the notification area. It uses no
  drivers or shell extensions and refuses folders that OneDrive, Mountain Duck or another sync app manages.

## Install

Download `WayfarerSetup-<version>.exe` from the [Releases](../../releases) page and run it.
It installs for your user only and needs no administrator rights. The installer is not code-signed,
so Windows SmartScreen may ask for confirmation (*More info*, then *Run anyway*).

Requires Windows 10 version 2004 or later, or Windows 11 (64-bit).

## Use

1. Open Wayfarer from the Start menu or its icon in the notification area.
2. Choose **Add a folder**, pick the folder, and enter the storage account name, container and
   account key (Azure portal: storage account, *Access keys*).
3. Wayfarer syncs right away and keeps syncing. Local changes upload within a couple of seconds;
   changes made in the container arrive within about 30 seconds.

Account keys are encrypted for your Windows account and never stored as plain text.

Removing a folder from Wayfarer, or uninstalling, never deletes anything from the container.
Downloaded files stay on the PC; online-only files are removed from the PC.

## Develop

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
