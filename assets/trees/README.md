# Tree designs

The world grows the trees saved here: each tree picks one design for its kind, turned and mirrored at random. Oaks grow in the lowlands, pines higher up.

**Where these came from:** `oak_*` and `pine_*` were grown by `TreeGrowth` (src/Core/World/Generation/TreeGrowth.cs), shaped after real English oaks, conical pines and an old Scots pine. To grow them again (this overwrites those files):

    Godot --path . -- --make-tree-designs

To look at them in a row on a platform, use `--demo-trees`, `--demo-trees=oak` or `--demo-trees=pine`.

**To make your own:** in creative mode (F4), build a tree from logs and leaves, away from other trees, aim at it and press **F7**. It's saved here as the next free `oak_N.json` or `pine_N.json` (pine if its trunk is pine). Press **F8** to grow the saved designs where you're aiming, as real trees you can chop down.

- New designs show up in new areas the next time you start the game. Places you've already changed keep their trees.
- To remove a design, delete its file.
- Files are plain JSON. With `"scale": "cells"`, positions are quarter-metre cells from the middle of the trunk's foot. Without it, they're 1 m blocks (older designs).
- A position is `[x, y, z]`, or `[x, y, z, r]` for a turned log. `r` is 1 for east–west, 2 for north–south, or 3 for a branch with bark on every face. 0, standing up, is left out.
- Everyone in a multiplayer game needs the same files here, or they can't join.
