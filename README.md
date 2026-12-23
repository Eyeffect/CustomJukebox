# Custom Jukebox

Custom Jukebox turns your own audio files into tapes for the vanilla
**Audio recorder** in Single Player Tarkov (SPT 5.0).

Drop music into a folder. Each file becomes a tape you can buy from Ragman.
The tape uses a vanilla cassette shell, and the artist and title are printed on
its label. The recorder plays the tape in the hideout and in raids.

Vanilla tapes are not changed.

---

## Features

- Each audio file in the music folder becomes a tape sold by Ragman
  (level 1, 15000 RUB by default).
- Five vanilla cassette shells are used. The shell choice is stable for each
  tape.
- The artist and title come from the file tags and are drawn on the label.
- Long tracks are capped at 20 minutes. Decoded audio is cached up to 512 MB.
- In a raid you can pause and resume the tape from the recorder menu or with
  the recorder key (`M` by default).
- The recorder menu has a volume row with 25%, 50%, 75% and 100% buttons.
- You can drop a tape on a recorder to play it.
- The tape stays in the recorder when you load it. Stop or eject it to get it
  back in your inventory.

---

## Requirements

- SPT 5.0 for Windows.
- BepInEx, which SPT already includes.
- Music files in `.mp3`, `.wav`, `.flac`, `.m4a` or `.wma` format.
  `.ogg` is not supported.

---

## Install

1. Close the SPT server and the game.
2. Download the latest release zip.
3. Extract the zip into your SPT folder, so it contains `BepInEx` and
   `SPT_Runtime` next to the SPT launcher.
   For example: `D:\Games\SPT-5.0-BE`.
4. Start the SPT server, then start the game.

After the first server start, the mod adds the tape of each audio file you
have. To check that it works, buy a tape from Ragman.

### Update

Close the server and the game, then extract the new release zip into your SPT
folder and overwrite the old files. Your music, settings and tapes are kept.

### Uninstall

Remove any mod tapes from your profile first. Then delete these files:

- `BepInEx\plugins\CustomJukebox\CustomJukebox.Client.dll`
- `SPT_Runtime\user\mods\CustomJukebox\CustomJukebox.Server.dll`

Your music folder and settings are kept. You can delete them by hand after
that.

---

## Add music

Put your files in:

```
<SPT folder>\BepInEx\plugins\CustomJukebox\tracks\
```

After you add or remove files, restart the SPT server, then the game.

- The tape name comes from the file tags: `Artist - Title`. If a file has no
  tags, the mod makes a name from the file name.
- The label shows the artist above the title. A file with no artist gets one
  larger title line.
- A track plays for the first 20 minutes at most. The rest is cut off.
- If you remove a file, new tapes for it are no longer sold. A tape you
  already bought stays in your profile, but it plays silence.

Supported formats: `.mp3`, `.wav`, `.flac`, `.m4a`, `.wma`.
`.ogg` is not supported because Windows cannot decode it in this game.

---

## Use

- **Buy tapes:** Ragman sells one tape for each audio file.
- **Play in the hideout:** Put the recorder in your special slot, then open
  the recorder panel and select a tape.
- **Play in a raid:** Put the recorder in your special slot. Open the recorder
  panel and select a tape. You can also drag a tape onto the recorder.
- **Pause and resume in a raid:** Right-click the recorder and select
  **Pause** or **Resume**. The recorder key (`M` by default) does the same.
- **Set volume:** Right-click the recorder and select 25%, 50%, 75% or 100%.
  The setting is saved for the next tape.
- **Stop:** Right-click the recorder and select **Stop**. The tape returns to
  your inventory.

The recorder holds the tape while it is loaded. If you drop, trade or lose the
recorder, the tape goes with it.

---

## Settings

Server settings: `<SPT folder>\SPT_Runtime\user\mods\CustomJukebox\config.json`
(created on the first server start).

```json
{
  "TracksPath": "D:\\Games\\SPT-5.0-BE\\BepInEx\\plugins\\CustomJukebox\\tracks",
  "Price": 15000
}
```

- `TracksPath` is the music folder. A relative path is resolved from the SPT
  folder.
- `Price` is the Ragman price in roubles.
- Restart the server after you change this file.

Client settings: `<SPT folder>\BepInEx\config\com.eye.customjukebox.cfg`

```ini
[General]
PlayFallback = true

[Audio]
MaxCachedMegabytes = 512
VolumePercent = 100
```

- `PlayFallback`: leave it on. It only acts when the game does not start a
  tape on its own.
- `MaxCachedMegabytes`: memory budget for decoded audio. `0` keeps every
  decoded tape in memory.
- `VolumePercent`: volume of mod tapes (25, 50, 75 or 100). The recorder
  volume buttons change the same value.

---

## Troubleshooting

**Ragman does not sell my tape.**
Check the file format and restart the server and the game. Look at the server
log for a line with `[CustomJukebox]`. Make sure `TracksPath` points to the
folder with your music.

**A tape says "no tape" or has no name.**
The file was removed from the music folder after you bought the tape. Put the
file back with the same name to play it again. The tape plays silence without
the file.

**A tape is silent.**
The first play decodes the file, so wait a moment and try again. Check that
the format is supported. Look at the client log for a line with
`failed to decode`.

**A tape shows an old icon after an update.**
The game keeps item icons on disk. Close the game, delete the `.png` files and
`index.json` in `<SPT folder>\SPT_Runtime\user\sptappdata\live\`, then start
the game again.

**I need logs for a bug report.**
The client log is
`<SPT folder>\BepInEx\plugins\CustomJukebox\jukebox-client.log`.
The server log is in the SPT server window and in `SPT_Runtime\user\logs\`.

---

## Known limits

- Sound is 2D. You hear the tape, but other players do not hear it from a
  position.
- A tape can look like one of five vanilla cassette shells.
- Each track plays for 20 minutes at most.
- Only the pocket special slot and secure containers accept a mod tape. Other
  containers with a fixed list do not.
- A tape inside a recorder has no separate item. If the recorder is lost, the
  tape is lost.
- Icon changes can need an icon cache clear. See **Troubleshooting**.

---

## Build from source

You need the .NET SDK and .NET 10 runtime, plus an SPT 5.0 install.

```powershell
.\build.ps1 -GamePath "D:\Games\SPT-5.0-BE"   # build both DLLs into build\
.\package.ps1 -GamePath "D:\Games\SPT-5.0-BE" # make dist\CustomJukebox-<version>.zip
```

Source code is in `src\`. The client is under `src\CustomJukebox.Client` and
the server is under `src\CustomJukebox.Server`.
