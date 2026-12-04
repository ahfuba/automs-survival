# Tree designs

The world grows the trees saved here instead of its built-in shapes.

**To make one:** in creative mode (F4), build a tree from logs and leaves, away from other trees, aim at it and press **F7**. It's saved here as `oak_1.json`, `oak_2.json` and so on (`pine_…` if its trunk is pine). Press **F8** to grow your saved designs where you're aiming, as real trees you can chop down.

- Oak designs grow in the lowlands, pine designs higher up. Each tree picks one of the designs for its kind, turned and mirrored at random.
- New designs show up in new areas the next time you start the game. Places you've already changed keep their trees.
- To remove a design, delete its file. Files are plain text, so you can also edit them by hand.
- Logs keep the way they lie. In a file, a block is `[x, y, z]`, or `[x, y, z, r]` for a turned log: `r` is 1 for east–west, 2 for north–south (0, standing up, is left out). Place a log against the side of another block in game to lay it down for a branch.
- Everyone in a multiplayer game needs the same files here, or they can't join.
