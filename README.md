# VRoid Mason Swap

Play **Red Faction Guerrilla Re-Mars-tered** (Steam) as your own **VRoid / VRM avatar** instead of Alec Mason.

- The avatar plays Mason's own animations.
- By default the avatar **keeps its own proportions**: Mason's skeleton is reshaped to fit the avatar,
  and the avatar is scaled so it stands exactly as tall as Mason.
- It is a single program. There are no .bat files, no command prompt and nothing else to install.
- It backs up the original files, and one click puts Mason back.

## Install

1. Download **[`release/VRoidMasonSwap.exe`](release/VRoidMasonSwap.exe)**. Save it anywhere, for example the Desktop.
2. In VRoid Studio, export your character as a **.vrm** file: **Camera/Exporter → Export → VRM**.
   VRM 0.x and VRM 1.0 both work, as do other VRM avatars that are not from VRoid.
3. Close the game, then double-click **VRoidMasonSwap.exe**. If Windows SmartScreen appears, click
   **More info → Run anyway**. The program is not code-signed.
4. Use the window in order:
   1. **Game folder** is found automatically from Steam. If it is not, click *Browse...* and pick the folder that
      contains `rfg.exe` (Steam → right-click the game → Manage → Browse local files).
   2. **VRoid avatar**: click *Browse...* or drag the `.vrm` file onto the window.
   3. **Options**: the defaults are usually right.
   4. Click **Preview** to see the converted avatar next to the skeleton the game will animate.
      Then click **Install avatar into the game**.
5. Start the game from Steam as usual.

To go back to Mason, click **Restore original Mason**. Steam's *Verify integrity of game files* also removes the mod.
To change avatars, simply install another one. The program always starts again from the original files.

## Options

| Option | What it does |
| --- | --- |
| **Keep the avatar's own proportions** (default) | Moves Mason's joints to where the avatar has them, so legs, arms and head keep their VRoid shape. The avatar is scaled to Mason's height. |
| **Fit the avatar onto Mason's skeleton** | Leaves Mason's skeleton untouched and stretches the avatar onto it. Use this if the default looks wrong in game, for example feet sinking into the ground or floating. |
| **Detail** | How many vertices the avatar keeps. Mason himself has about 2,700, and VRoid avatars usually have 30,000–60,000. *Balanced* (9,000) is the default. If the game crashes or the avatar is invisible, choose *Low*. |
| **Height** | 100% means the same height as Mason. |

## What it changes

All changes are made inside the game's `data` folder, and originals are backed up to `data\VRoidMasonSwap_Backup`.

- **Mason's body mesh**: replaced by the avatar, skinned to Mason's bones.
- **Mason's textures**: the avatar's textures are packed into Mason's texture slots.
- **Mason's skeleton** (keep-proportions mode only): reshaped to the avatar.
- **`character.xtbl`**: Mason's separate head, coat and armour pieces are hidden, so they are not drawn on top of
  the avatar. The avatar's own head and hair are part of its body mesh, the same way the game handles story
  characters that have no separate head.
- **The streaming tables** (`.asm_pc`) are updated to match the new file sizes.

Before anything is written, the program checks that it understands Mason's files. It re-encodes the original
mesh and confirms it comes out identical, and it confirms the streaming tables match the vanilla archives.
If any check fails, it stops and changes nothing.

## Troubleshooting

- **"Windows did not allow writing to the game folder"**: close Steam and the game, or right-click the exe and
  choose *Run as administrator*.
- **"Could not identify these bones in Mason's skeleton"**: please send the log. The program now understands Mason's
  twist-bone arms (`l-upperarmtwist1`, `l-foretwist`, ...), but other unusual bone names may still need adding.
- **The game crashes on loading a save, or the avatar is invisible**: reinstall with *Detail: Low*. If it still
  fails, click *Restore original Mason* and send the log file (`%APPDATA%\VRoidMasonSwap\last_log.txt`) with a bug report.
- **Arms or legs bend strangely**: try *Fit the avatar onto Mason's skeleton*.
- **Hair or skirts clip through the legs while running**: Mason's animations have no physics for hair and skirts,
  so long hair and skirts move rigidly with the body. Shorter hair and trousers look best.
- **Transparent parts look solid or are missing**: the game only offers Mason's texture slots. Fully transparent
  parts are removed, and partly transparent parts are drawn solid.
- **After a game update**, the mod may be gone, because Steam replaced the files. Install it again.

## Limitations

- The **multiplayer** Mason variant is changed too, because it uses the same body mesh. Other players see their own game files.
- If a cutscene uses a different Mason model, that scene still shows the original Mason.
- Facial expressions and blend shapes are not carried over, so the avatar keeps its default face.
- Respect your avatar's license. VRoid Studio lets you set one when you export, and the program shows it when you
  pick a file.

## For developers

The source is a .NET 8 solution:

- `src/VRoidMasonSwap.Core`: game formats (packfiles, str2/asm, peg textures, character meshes, rigs, xtbl), the
  VRM loader, retargeting, mesh reduction, texture atlas and DXT compression, and the installer.
- `src/VRoidMasonSwap`: the Windows Forms app.
- `tests/VRoidMasonSwap.Tests`: tests. The end-to-end test builds a complete fake game install in the real file
  formats, then installs, re-reads, verifies and restores it with real VRM avatars. Format round-trip tests run
  on real game archives when `RFG_SAMPLES` points at a folder of them. No game files are in this repository.

To build the exe: `dotnet publish src/VRoidMasonSwap -c Release -o release`.

Licensed under the MIT License. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for credits.
