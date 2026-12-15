<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-dark.png">
    <img src="assets/logo-light.png" alt="Simplifiarr" width="320">
  </picture>
</h1>

**Simple tools for a complex system.**

Simplifiarr is a Windows web app that sits beside your media server apps and
looks after what none of them do on their own: the state of your libraries,
their artwork and details, the space on your drives, and your seeding torrents.

## What it does

- **Tidies your libraries.** Finds duplicates and extra versions across drives,
  fixes split or missing folders, finds files that won't play, and sorts out
  and converts music.
- **Makes them look right.** Posters and other artwork, missing covers,
  collections, music playlists, and fixing titles' details (metadata fixing is
  a work in progress).
- **Manages drive space.** Keeps a drive under the limit you set, shows what
  nobody watches, clears junk, finds smaller releases, and can remove watched
  shows and movies by rules you write.
- **Looks after seeding.** Warns about hit-and-runs, puts seeds and libraries on
  the same drive, cross-seeds, and rebuilds torrents from your files.
- **Saves space with hardlinks.** A download can sit in your library and keep
  seeding while taking up the space of one file.

Some tools, including the automatic rules, cross-seeding and size reduction,
are hidden on a new install. Turn on **Show advanced tools in the menu** under
**Settings → Scanning**. The **Help** page in the app explains every page.

## Your files

- Most things removed from a library go to **Quarantine** on the same drive,
  where you can restore them. Space is freed when you delete them from there.
- Some things are deleted **for good**: old copies after a move has been
  checked, duplicate downloads that match the library byte for byte (and the
  junk beside them), empty folders, a replaced cover picture, and anything a
  rolling rule is set to delete permanently. The Windows Recycle Bin is not
  used.
- Scans only look. Changes happen when you ask, unless you turn on one of the
  automatic options.
- Cross-seeds and rebuilt torrents are checked piece by piece and added
  stopped.

## Requirements

- Windows with NTFS drives. Hardlinks only work within one drive.
- Optional: [FFmpeg](https://ffmpeg.org/) for video details and music
  conversion, and [7-Zip](https://www.7-zip.org/) for unpacking releases.

Simplifiarr works with just your folders. These add more:

| App | For |
|---|---|
| qBittorrent | Everything to do with seeding |
| Radarr, Sonarr, Lidarr | Exact titles and naming, and staying up to date after changes |
| Prowlarr | Cross-seeding, rebuilding and smaller releases |
| Jellyfin | Artwork, collections, playlists and watch history |
| Seerr (Jellyseerr or Overseerr) | Who asked for what |
| Calibre | Book details |

Some artwork and metadata sources need your own free API key.

## Install

1. Download **Simplifiarr-Setup-x.y.z.exe** from the
   [latest release](https://github.com/Simplifiarr/Simplifiarr/releases/latest)
   and run it. It installs a Windows service, on port 6481 unless you pick
   another. The installer isn't code-signed, so Windows may warn you: choose
   **More info**, then **Run anyway**.
2. Open <http://localhost:6481> and add your drives under **Settings**.
3. Add your apps under **Connections**, then press **Scan**.

To check a download, compare `Get-FileHash` on the installer with the release's
**SHA256SUMS.txt**.

To use it from other devices, tick the network option in the installer.
Simplifiarr has no login, so keep it on your home network or a private one such
as Tailscale, never open to the internet.

It updates itself from the **Updates** page, on the Stable or Nightly channel.
Your settings and data (in `%ProgramData%\Simplifiarr` by default) are kept.

### Releases to avoid

Don't stay on **1.0.0 to 1.1.0**. They sent removed files to a hidden Recycle
Bin that is never emptied. Installing the latest release fixes it.

<details>
<summary>Getting that space back</summary>

In an administrator PowerShell, this shows what each drive's hidden bin holds:

```powershell
foreach ($d in (Get-PSDrive -PSProvider FileSystem).Name) { $p = "${d}:\`$Recycle.Bin\S-1-5-18"; if (Test-Path -LiteralPath $p) { '{0}: {1:N1} GB' -f $d, ((Get-ChildItem -LiteralPath $p -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum / 1GB) } }
```

This deletes those files for good, one drive at a time:

```powershell
Remove-Item 'C:\$Recycle.Bin\S-1-5-18\*' -Recurse -Force
```

</details>

## Folder setup

Each drive needs its downloads folder and library folders on that same drive.
This creates them (add `-WhatIf` to preview):

```powershell
.\scripts\new-media-folders.ps1 -Drive D
```

## Development

Needs the .NET 10 SDK.

```powershell
dotnet run --project Simplifiarr.Web
dotnet test Simplifiarr.slnx
```

`scripts\install-service.ps1` and `scripts\update-service.ps1` (run as
administrator) install your own build as a service. Pushing a `v*` tag makes a
release, and every push to `main` makes a nightly build.

## Support

Report problems from **About & support → Logs & support** in the app, which
makes a redacted log bundle. Simplifiarr is free; if it helps you, you can
[buy me a coffee](https://ko-fi.com/simplifiarr).

## License

[GNU General Public License v3.0](LICENSE).
