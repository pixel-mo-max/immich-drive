# Immich Drive

*[Version française](README.fr.md)*

Your [Immich](https://immich.app) albums in Windows Explorer, as virtual files: they show up with their real size and thumbnail, and are downloaded only when you open them. It works much like the Nextcloud or OneDrive client.

![Main window, with two albums synced](docs/window.png)

> **Beta.** Tested end to end against a simulated Immich server (v2 and v4 APIs), and used so far on only one real server. Start with a small album and keep a backup of your Immich library.
>
> This is an independent project, not affiliated with or endorsed by the Immich team.

## Features

- Pick the albums to sync, into one main folder or a folder of your choice for each album
- Files stay online until opened; "Free up space" and "Always keep on this device" work from Explorer
- Thumbnails come from Immich, without downloading the originals
- Two-way sync: photos and videos dropped in a folder are uploaded and added to the album, without duplicates
- Connects with an API key only, encrypted on your PC by Windows (DPAPI)
- In English or French, following the language of Windows (can be changed in Settings)
- A single small executable, with no runtime to install and no admin rights needed

## Install

Requires 64-bit Windows 10 (1809 or later) or Windows 11, and a local NTFS drive.

1. Download `ImmichDrive.exe` from the [Releases page](https://github.com/pixel-mo-max/immich-drive/releases) and put it in a permanent folder.
2. In Immich, open Account Settings, then API Keys, and create a key with these permissions:
   `album.read`, `asset.read`, `asset.download`, `asset.view`, `asset.upload`, `albumAsset.create`, `albumAsset.delete`.
   Add `asset.delete` only if you want the app to restore a photo from the trash when you drop it in a folder again.
3. Start the app, enter your server address and the key, then tick your albums.

The executable is not signed yet, so Windows may warn about an unknown publisher. Each release lists its SHA-256 hash, which you can compare with `Get-FileHash ImmichDrive.exe`. You can also build it yourself in a few seconds (see below).

## What happens when...

| You... | Result |
|---|---|
| open a virtual file | It is downloaded and stays on disk |
| add a photo or video to a folder | It is uploaded and added to the album |
| edit a photo | The new version is uploaded and replaces the old one in the album; the original stays in your library |
| delete a file | It is removed from the album, **never** from your Immich library. You are asked to confirm beyond 20 files, or when a whole album of 3 files or more disappears |
| move a file to another album's folder | It moves between albums in Immich too |
| remove a photo from an album in Immich | It is removed from the folder (to the Recycle Bin if it had been downloaded) |
| untick an album, or delete its folder | Syncing stops; the album is untouched in Immich |
| rename a file | The new name stays local: Immich cannot rename originals |

## Known limitations

- The app must be running to open a file that is still virtual.
- Only the still image of a Live Photo is synced.
- Changes made in Immich take about a minute to arrive.
- The first display of a large album is slow. Installing "WebP Image Extensions" from the Microsoft Store may help.
- Very large albums (several thousand photos) have not been tested.

## Uninstall

Use "Disconnect..." in the Settings tab, then delete the executable and `%APPDATA%\ImmichDrive`. Files you had downloaded are kept.

## Privacy

The app talks only to the Immich server you enter. There is no telemetry. The log, `%APPDATA%\ImmichDrive\ImmichDrive.log`, stays on your PC; it contains file and album names, so read it before sharing it.

## Build

No SDK is needed: the C# compiler included with Windows is enough.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1          # dist\ImmichDrive.exe
powershell -ExecutionPolicy Bypass -File build.ps1 -Tests   # also dist\tests\Tests.exe
```

`Tests.exe` runs end-to-end tests with real virtual files against a simulated server, in a temporary folder of your user profile. `Tests.exe --serve` starts the simulated server alone. See [CONTRIBUTING.md](CONTRIBUTING.md).

## About

Written with the help of an AI assistant (Claude). Reviews, bug reports and fixes are welcome.

If the app is useful to you, you can [buy me a coffee](https://ko-fi.com/maelo4279).

## License

Copyright (C) 2026 Maël. Released under the [GNU Affero General Public License, version 3](LICENSE). It comes with no warranty.
