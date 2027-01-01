# Spire Spirit (塔灵)

[简体中文](README.md)

An AI mod for *Slay the Spire 2*. A small panel at the top right shows what it would play next, or it plays the whole run for you. The model was trained in Dread mode. The Ironclad comes first; it plays Standard mode (A10) as well.

| Ironclad | SpireNet v2.2 (the model it started from) | Spire Spirit |
|---|---|---|
| Dread | 37.7% | **72.9%** |
| Standard, A10 | 93.7% | **97.2%** |

Both models played the same 10,000 seeds in each mode. Game version v0.115.0, no save and load, no search, no look at the random seed. The AI only uses what is visible on the screen; it does not know the order of the draw pile.

This is the source code of the mod; the ready-to-play version is under [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest). It is a modified version of [sts2-ai](https://github.com/lithegreat/sts2-ai) v0.3.5 by lithegreat. The first commit holds the upstream files as they were, the later commits are our changes.

## Install

You do not have to build anything to play:

1. In Steam, right-click the game → Properties → Game Versions & Betas, select `public-beta` and let it update. The mod needs v0.115.0 or newer, and Dread mode is only on this branch for now.
2. Download the zip that starts with `SpireSpirit` (about 39 MB) from [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest). The Ironclad model is inside. You do not need the `Source code` files next to it.
3. Unzip it and put the whole `Sts2SpireSpirit` folder into the game's `mods` folder; create `mods` if it is not there. Right-click the game in Steam → Manage → Browse local files opens the place:
   - Windows and Linux: `mods` sits in the same folder as the game program `SlayTheSpire2`.
   - Mac: right-click `SlayTheSpire2.app` → Show Package Contents; `mods` goes into `Contents/MacOS`.
4. Start the game. The first time it asks "Load Mods?". Choose "Load Mods": the game closes, and the mod is there when you open it again.
5. Start a run with the Ironclad. The panel is at the top right.

It starts in Advice mode: it recommends and leaves the clicking to you. F7 plays one step, F8 changes the mode, F9 the speed in fights (the pause outside fights is in the settings), F10 folds or opens the panel. SpireAdvisor and sts2-ai use the same keys; if you have one of them as well, keep only one on in the game's Mod Settings.

With mods on, the game uses a separate copy of your saves; the normal ones stay as they are. To update, delete the old `Sts2SpireSpirit` folder before you put in the new one. To uninstall, delete that folder.

Tested on a Mac so far. If something goes wrong on Windows or Linux, please open an [issue](https://github.com/Roushelfy/spire-spirit/issues).

## What is different from upstream

- An Ironclad model trained on in Dread mode, starting from SpireNet v2.2. The code that reads the game, the vocabulary and the option masks follow the version it was trained with.
- A new panel, `src/Sts2Rl.PlayerMod/DreadHud.cs`: one win chance, three modes, the options for this step. Folded up, a button with the win chance stays in the top bar and opens it again.
- Auto run closes the screens that only wait for a click: tutorials, the cards made by Pandora's Box, the lines of an Ancient. It leaves alone what you have opened yourself (deck, map, pause menu).
- Multiplayer uses the same solo model: it looks at your own character only and leaves out teammates and multiplayer-only cards.
- A switch in the settings starts the next run by itself in auto run; the way through the menus comes from spire-advisor.
- The co-op model and the other characters are gone.

## Building it

You need the .NET 9 SDK, Python 3 and a copy of the game (v0.115.0).

```bash
git clone --recursive https://github.com/Roushelfy/spire-spirit.git
cd spire-spirit
mkdir -p runtime/game/data_sts2_windows_x86_64 runtime/publicized
```

Copy `sts2.dll`, `GodotSharp.dll` and `0Harmony.dll` from the game into `runtime/game/data_sts2_windows_x86_64`. On Windows they are in the folder `data_sts2_windows_x86_64`, on a Mac in `SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64`; the target folder is the same on every system. Then:

```bash
dotnet run --project third_party/sts2-ai-core/tools/Publicizer -- runtime/game/data_sts2_windows_x86_64/sts2.dll runtime/publicized/sts2.dll
dotnet run --project tests/Sts2Rl.Tests -c Release
python3 scripts/package.py --model IRONCLAD.snm --out FOLDER
```

The last command builds the mod, checks it against the Workshop rules and puts the result into `FOLDER/content`. It uploads nothing. Copy `content` to `mods/Sts2SpireSpirit` in the game folder to use it.

`IRONCLAD.snm` is the model. It is not in the repository; take it from the `models` folder in the zip under [Releases](https://github.com/Roushelfy/spire-spirit/releases/latest). `python/sts2_export/export_spirenet.py` exports your own weights and needs the Python code of [SpireNet](https://github.com/YuuLuo/spirenet).

## Credits

- [SpireNet](https://github.com/YuuLuo/spirenet) and [spire-advisor](https://github.com/YuuLuo/spire-advisor) by YuuLuo, MIT License. The model was trained on from SpireNet v2.2; the code that reads the game and the look of the panel come from spire-advisor.
- [sts2-ai](https://github.com/lithegreat/sts2-ai) and [sts2-ai-core](https://github.com/lithegreat/sts2-ai-core), Copyright (C) 2026 Hengsheng Li (lithegreat), GPL-3.0-or-later. The rest of the mod is built on them.

## License

[GPL-3.0-or-later](LICENSE), the same as upstream. The parts from SpireNet and spire-advisor stay under the MIT License, see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Text and data from the game belong to Mega Crit.
