# Automs Survival (working title)

A procedurally generated survival builder, made for multiplayer. Gather, build, fight monsters, and engineer working machines and vehicles. The world is voxels underneath, so digging and building stay clean, but natural terrain is smooth rather than blocky.

> **Early development.** What's here is the world foundation and the start of the survival loop. Expect things to change and break.

## What works so far

- Seeded terrain with smooth natural shapes, and crisp blocks wherever a player has dug or built
- Mining with break times, placing blocks, item drops and pickup
- Inventory, hotbar, and crafting (2 × 2 in the inventory, 3 × 3 at a workbench)
- Block physics: anything that loses its connection to the ground falls as one body, and cut trees topple from the cut. Every block has a physical material (weight, friction, how hard a hit it takes, and more).
- Footstep sounds for each ground type, and leaves rustle when broken
- Tree designs: build a tree in game and save it, and the world grows your designs
- Block rotation: logs lie along the face you place them against; blocks with a front face toward you
- Multiplayer: host a game, join one, or run a dedicated server

The full design and roadmap are in [PLAN.md](PLAN.md).

## Running it

You need:

- [Godot 4.7 .NET](https://godotengine.org/download) (the .NET/mono build)
- The [.NET 10 SDK](https://dotnet.microsoft.com/download)

Put the Godot folder on your Desktop, or set the `GODOT` environment variable to its `.exe`. Then, from the project folder in PowerShell:

```powershell
.\run                     # single-player
.\run -Host               # play and let others join (port 24680)
.\run -Join 192.168.1.20  # join someone
.\run -Server             # dedicated server
.\run -Editor             # open in the Godot editor
.\run -Test               # run the unit tests
```

Add `-Name Alex` to set your player name, or `-Seed 12345` to pick a world seed.

## Controls

| Key | Action |
|---|---|
| W A S D | Move |
| Space | Jump |
| Ctrl | Sprint |
| Shift | Sneak (you won't walk off edges) |
| Left mouse | Break a block |
| Right mouse | Place a block or use a workbench |
| Middle mouse | Pick the block you're looking at |
| 1–9 or mouse wheel | Choose a hotbar slot |
| E | Inventory |
| Q | Drop one item (Ctrl+Q drops the stack) |
| F | Toggle flying |
| F4 | Toggle creative mode |
| F5 | Toggle third-person camera |
| F7 | Save the tree you're aiming at as a tree design (see [assets/trees](assets/trees/README.md)) |
| F8 | Grow your saved tree designs where you're aiming |
| Esc | Release the mouse |

## Project layout

- `src/Core` holds the game rules: world, generation, meshing, items and saving. It doesn't depend on Godot and has unit tests in `tests/Core.Tests`.
- `src/Game` is the Godot side: rendering, physics, networking, player, UI and audio.
- `assets` holds textures and sounds. Sound credits are in [assets/sounds/CREDITS.md](assets/sounds/CREDITS.md).

## Credits

Textures by the developer. All sounds are CC0, from Freesound; see [assets/sounds/CREDITS.md](assets/sounds/CREDITS.md).

This game was developed with AI.

## License

MIT, see [LICENSE](LICENSE). The sounds keep their own CC0 licenses.
