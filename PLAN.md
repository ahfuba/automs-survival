# Game Plan (working title: Automs Survival)

A procedurally generated survival builder for multiplayer. It plays like modded Minecraft with Create and Aeronautics, and it looks and feels like Valheim. You gather, build, cook, farm, adventure, fight monsters and engineer machines and vehicles, then take on a final boss.

---

## 1. Design pillars

Every feature should serve at least one of these:

1. **Build anything, and it works.** Builds can run on real mechanical power and move as vehicles.
2. **A world worth exploring.** Natural, atmospheric terrain that isn't blocky, with biomes that get more dangerous and rewarding.
3. **Gentle progression.** The game never overwhelms you. Each new material unlocks a handful of new ideas.
4. **Better together.** Everything works in co-op, and big projects are more fun with friends.

**Not a pure sandbox:** there are monsters, a resource economy, bosses that gate progress, and a final boss as the goal.

---

## 2. Technical foundation

| Area | Decision |
|---|---|
| Engine | Godot 4.x (latest stable, .NET edition), all code in C# |
| Physics | Jolt (built into Godot 4.4+) |
| World data | 3D voxel grid of **1 m cells**, 16³ chunks, streamed around players. A ¼ m grid was tried (2026-12-04/05) and dropped on 2026-12-05 after the user played it ("looked great but feels too shitty"); it's kept on the `fine-grid` branch. The performance work done for it stayed. Code still converts through `Grid`, so the scale is one number. |
| Block size | 1 m blocks; the player is about 1.8 m tall (two blocks = player height, as in Minecraft). Ledges up to half a block are walked up; whole blocks need a jump. |
| Voxel engine | Our own, written from scratch (no `godot_voxel` module), with stock Godot |
| Terrain look | **Crisp voxels everywhere** (decided with the user on 2026-12-04, replacing surface-nets smoothing). What keeps the world from looking like a stack of cubes is the trees: their branches are thinner than a block (see "Grown trees"). |
| Build look | Grid-snapped, detailed meshes per block (beveled logs, planks, stone) plus shapes such as slopes and stairs |
| Art style | Pixel-art textures the user makes (16×16 per block, seamless), nearest-neighbor filtering, with Valheim-style lighting and fog doing the atmosphere. Blocks can have separate top and side textures (log bark and rings; grass top and side). |
| Block textures | 16 × 16 pixel art in `assets/textures/blocks`, one Texture2DArray. Faces look for `name_top`, `name_side`, `name_bottom`, then `name`; a bottom with neither uses the top (or names set on the block, e.g. grass bottom = dirt, logs' sides = `*_log_bark`). Textures are laid one per metre, lined up with the blocks; a branch thinner than its block shows the middle of its texture. Natural materials turn and mirror their texture randomly per block (sides with their own texture only mirror, so they stay upright); stone (layered texture), planks and workbenches keep a fixed orientation. Leaves are cutout: transparent texture pixels are see-through. Blocks without a file use their fallback color. |
| Terrain blending | Per block: a **blend priority** (or none) and a **reach**. Where materials meet, the higher priority spreads over the lower along a noisy edge that is **pixel-stepped** to the texture grid, so it stays crisp pixel art. Blocks without a priority (stone, deepslate, bedrock) keep hard edges. Starting values: sand 3, dirt 2, grass 1. Blocks a player placed don't blend; faces dug into natural ground do (changed 2026-12-03 after the user's testing). Decided with the user on 2026-12-03; built 2026-12-03 (blend sources must be open to the air next to the face, so buried dirt never bleeds through). |
| Networking | Server-authoritative. Clients send inputs; the server owns the world. Single-player runs a local server. |
| Hosting | Public servers like Minecraft: a dedicated headless server build is a primary target from the start, and listen servers (one player hosts) work too. Player count is "as many as the server can handle". |
| Saves | Server-side, region files of chunks plus entity and contraption data |

### Architecture rules (decided now so we don't rewrite later)
- **Every gameplay change goes through the server.** Clients predict their own movement only.
- **Simulation is separate from presentation.** World, machine and contraption logic never depends on rendering, so it can run headless.
- **Data-driven content.** Blocks, items, recipes, creatures and biomes are defined in resource files, not hard-coded.
- **Deterministic world generation from a seed.** Chunks are generated on demand, and only modified chunks are saved and sent over the network.
- **Machines run on a fixed tick** (for example 20 per second) on the server. Clients get state changes, not every tick.
- **Finite, wrap-ready world.** The world is a flat grid underneath, never a true sphere. All world positions, distances and chunk lookups go through one small set of coordinate helpers, so east–west wrapping (and other "round world" features) can be switched on later without rewriting systems. Wrapping starts **off**.
- **Floating origin.** Coordinates are re-centered around each player, so precision holds kilometers from the center. Needed for any large world.
- **Built to scale for public servers.** Each client is sent only the chunks and entities near them (interest management). Only unloaded areas stop simulating. The network protocol is compact, with no full-chunk resends after small edits.

### Performance architecture (decided 2026-12-05)

The voxel world is not treated as an ordinary Godot scene. Goal: no frame over about 25 ms while flying, loading, felling or editing.

- **Players and items collide with the cell grid directly** (`GridCollision`, Minecraft-style swept boxes), never with terrain colliders in the physics engine. It costs microseconds and edits are free. Cells in chunks that aren't loaded count as solid, so nothing falls through ground that hasn't arrived. The engine is only asked about block bodies.
- **Terrain colliders exist only around moving block bodies.** A chunk near one gets its solid cells merged into boxes on a worker thread and becomes one static physics-server body, with all its shapes added before it enters the physics world. With nothing falling there are no terrain colliders at all.
- **Chunks are drawn through the RenderingServer** (mesh and instance RIDs, no nodes). Meshing and packing run on worker threads; the main thread only creates the mesh. Rendering-server calls from workers wait for the main thread, so they are never made from a worker the main thread is waiting on.
- **One frame budget** (`FrameBudget`, about 4 ms) is shared by all main-thread work that can wait: chunk meshes, body ground and the like. Work beyond it waits for the next frame.
- **One worker pool** (`Workers`): below-normal priority, all cores but four, so background work never starves the game's own threads.
- **Big jobs are spread over frames.** A felled tree appears as a frozen body identical to the standing tree, its cells leave the world a few thousand per frame, and only then does it fall. Big edits remesh in the background while the old mesh stays on screen.
- **Hot paths read cells in bulk** (`CellReader`: cached chunk, whole-row copies), reuse their buffers and avoid LINQ in per-frame code. Debug builds are optimized, so what we test is what players get.
- **Never wait on another thread from the main thread.** Asking the rendering server anything back (a mesh's surface count, say) waits for the render thread to finish drawing, up to tens of milliseconds. Code is compiled ahead on a background thread at start (`JitWarmup`), and methods with loops are compiled optimized from the start, so nothing compiles in the middle of a fell.
- **Measure, don't guess:** `--debug-hitches=25` reports every slow frame with what it spent its time on, and the `--demo-*` runs (fly, fell, walk, drops) repeat the same scene for before/after numbers.

### Modular, tag-driven architecture (future-proofing)

Lessons from Minecraft's breaking updates (the 1.13 "flattening" of IDs, rendering rewrites that broke mods, the 1.17/1.18 world height change that needed world conversion):

- **The base game is a mod.** Vanilla content (blocks, items, creatures, recipes, biomes) is a content pack loaded through the same API mods use. If the game can do it, mods can do it.
- **Namespaced IDs, never numbers.** Everything is identified by a name such as `base:oak_log` or `somemod:copper_gear`. Numeric IDs exist only at runtime and inside each chunk's own palette, so adding or removing content never shifts IDs and corrupts worlds.
- **Tags instead of checks against specific blocks.** Behavior asks "is this in `#base:logs`?" or "`#base:mineable/axe`?", never "is this oak log?". Mods join tags to fit into existing systems without changing code. Tags work for blocks, items, fluids, gases, creatures and biomes.
- **Everything is data where possible:** recipes, loot tables, tags, worldgen features, biomes, fluids, food buffs, sounds, and translations (all text goes through translation keys).
- **No hard-coded world constants.** World height, layers, chunk size and similar values are read from world settings, so they can change without a rewrite.
- **Versioned saves with migrations.** Every saved piece of data carries a format version. When the format changes, a migration step upgrades old saves automatically and loses nothing.
- **Stable public interfaces between modules.** World, rendering, networking, machines and so on talk through defined interfaces, so one can be rewritten without breaking the others or mods.
- **Events for everything significant.** Block placed or broken, entity damaged, chunk loaded, item crafted, and so on. Plugins and mods can listen, change or cancel them (this is also how land protection works).

### Element model (clear separation, without Minecraft's walls)

Minecraft splits the world into hard categories (block, block entity, entity), and each is locked to one way of storing, updating and drawing it. That limits mods: a block can't be bigger than one cell or move, an entity can't sit in the grid, and moving builds (Create, Aeronautics) need heavy workarounds.

Here, **what an element is** is kept separate from **where it lives** and **how it's drawn**. Each is its own independent layer.

**1. Definition: what it is.** Every block, item, creature or machine is one data definition built from optional parts (components):
- shape (one cell, multi-cell, or free-form)
- behavior (ticks, reacts to power, has an inventory)
- physics (mass, collision)
- appearance (which renderer and textures)

A mod adds a new element by combining parts, not by fitting one of three fixed boxes.

**2. Placement: where it lives.** The same element can live in any of these:
- **terrain grid:** the fixed, axis-aligned world voxels (dirt, stone, ore), drawn as crisp cells
- **build grid:** every build has its own grid with its own position and **rotation** (see "Gathering and building"). A moving contraption is simply a build grid that isn't anchored. It's identical code, so a machine works the same in a house and on an airship.
- **free:** loose in the world with its own position (creatures, dropped items, projectiles)

Elements can move between placements: a section of wall drops off and becomes a fallen piece, a ship lands and becomes ground again.

**3. Rendering: how it's drawn.** Chosen by the element's appearance part, not its category:
- **baked:** merged into its grid's mesh; cheapest, for static blocks
- **instanced:** drawn on the GPU in bulk and animated on the client, for spinning gears or swaying crops
- **standalone:** its own model and animations, for creatures and complex machines

**4. Effects: particles, sounds, shaders.** Client-side presentation, triggered by events the server sends ("block broken here", "engine started"). They are never simulated or networked themselves. Mods can register new effects and shaders.

**Networking follows the layers:** grid edits send cell changes, free elements send positions near each player, and animated or instanced parts send only state changes (for example "speed is now 32 rpm").

---

## 3. Core systems

### World and generation
- **Terrain (built 2026-12-08, see `TerrainGenerator`):**
  - **Landforms (reworked 2026-12-08, see `Landforms.cs`):** one slow "how far inland" field shapes the world, with a finer ripple for bays, coves and headlands. About a third of it is sea.
    - **Sea floor:** a continental shelf from the shore down to about −10 m, a slope to −55 m, then a deep floor to about −70 m (median depth about 30 m). Gravel, clay or sand beds more than 6 m down.
    - **Coasts:** most are gentle, with a sand beach 1–2.5 m high; along some the land stands up as a sea-cliff plateau 8–18 m high.
    - **Land:** lowlands to about 16 m, uplands to about 34 m, then whatever the biome makes of it (below): land median about 20 m, 90th percentile about 135 m, the great ranges 400–590 m.
    - **Rivers (2026-12-08, see `Rivers.cs`):** networks routed downhill on a 32 m grid from springs in the hills to the sea (steepest way down; out of a hollow over a low rim; given up if they can't reach the sea within 2.8 km). Tributaries join; a river widens and deepens downstream with what its springs and the small streams along it bring: 4 m across at a spring, about 10 m near the sea, up to 16 m where rivers meet. The water's surface never rises downstream: it follows the land and cuts gorges through rises; where the land drops off a cliff or terrace it drops at once (a waterfall, with a plunge pool). They run in pools and drops: a sill under the water at each drop's lip, so every reach holds a pool and only its top spills on (rapids in steep country). Banks two metres over the water (levees where the land is lower), valleys back up to the land, meanders from warped distances. Lakes keep away from rivers.
    - **Lakes:** in hollows of the lowlands and uplands, 18–52 m across and 3–10 m deep, with a lip all round so the water stays in; finite water (not a reservoir), banks of sand or clay.
    - **Kept watertight:** caves stay under the deepest sea floor along coasts, 20 m down near rivers and well under a lake's bed; ravines don't cut low ground or lakes. Checked by a leak test over lakes, coasts and rivers.
    - **Spawn:** the nearest dry land to the world's middle.
    - Fractal noise shifts each octave off the others' lattice, so the landscape near the origin isn't a flat plane.
  - **Shape:** a height per column (from the landforms above, plus hills and mountain ridges), with slopes broken into ledges of 2–4 m and, in places, terraces with near-vertical cliffs. 3D noise roughens it within a band around that height: a few metres on meadows, up to about 10 m in rocky country, which gives overhangs, ledges and arches.
  - **Carving:** caverns (rare near the surface, bigger in the deepslate), winding tunnels that open as cave mouths, and ravines: narrow V-shaped cuts, 25–50 m deep, running for hundreds of metres.
  - **Surface:** grass over 3–6 m of dirt; sand over sandstone on beaches and shallow sea floors; bare rock on cliffs, steep faces and rocky ground (thin soil there).
  - **Kinds of rock:** stone, limestone (in beds, upper layers), granite, marble, basalt (deeper), deepslate, from slow 3D noise.
  - **Ores by depth:** coal (high), copper (around sea level), iron and zinc (middle depths), gold (deep), sulfur (in basalt), lift crystal (deepslate). Gravel and clay pockets too.
  - **Cave minerals:** stalactites and stalagmites (tapering dripstone, commoner in limestone), flowstone on limestone cave floors, quartz geodes in calcite shells.
  - **On top:** boulders, and rock spires (some banded) in rocky country, not in lakes; trees only on grass, and none whose low limb would rest on a hillside.
  - Generation is about 3 ms a chunk (2 ms before biomes). A chunk and a single-cell lookup share one rule set, so they always agree (checked in `TerrainTests`).
  - New blocks have generated placeholder textures (ores: coloured speckles on stone) until they get art.
  - **Biomes (begun 2026-12-08, see `BiomeType.cs`, `Biomes.cs`):** registered content like blocks (`GameContent.Biomes`), so mods can add them. Every column has a climate: temperature and moisture from slow noises, how strongly a mountain range rises there (long winding lines from a ridged noise, present only in parts of the world), and the distance from the world's middle. Each biome names the climate it likes and how far out it starts; a column takes every biome by how well it fits, blended over a few hundred metres, and the blend sets the land's lift, hills, ridges and flattening, how thick the trees grow, the share of pines, the tree line and the snow line.
    - **Meadows** (about 45% of the land): open rolling grassland with groves, everywhere, all of the middle. **Forest** (about 25%, from 600 m out): thick woods over bigger hills. **Swamp** (about 7%, from 1.8 km): flat wet lowland, trees below 30 m. **Highlands** (about 14%, from 1.5 km): lifted rolling country with rocky ridges to 200–300 m and pine woods; they flank the ranges. **Mountains** (about 10%, from 2.8 km): the great ranges, massifs of 400–590 m along the range lines, pines up to 270 m, snow above about 310 m (patchy at its edge, none on steep rock).
    - Snow is a new block (a soft powder over rock).
    - Rivers and springs are unchanged: springs only rise between 22 and 160 m, so the high ranges are crossed by rivers only from their foothills down.
    - Not yet: biome-specific ground (sand deserts, mud in the swamp, gravel screes), plants and creatures per biome, danger and loot rising outward, and the progression tiers below.
- Biomes chosen by temperature, moisture and distance from spawn (danger grows outward, as in Valheim): begun, see above
- Vegetation and points of interest (ruins, camps, dungeons)
- Water, lava and other fluids follow the fluid and gas simulation below
- **Long view distance (LOD), like the Distant Horizons mod.** Nearby chunks render at full detail. Beyond that, terrain renders in simplified, lower-detail rings out to many kilometers.
  - Far terrain is generated **on the client from the world seed**, so it costs the server and network nothing.
  - Areas players have changed get compact low-detail summaries from the server, so big builds also show from far away.
  - Smooth terrain simplifies well at a distance, which suits the Valheim look of mountains on the horizon.
  - Built on top of the normal chunk system after Phase 1, with no change to chunk size (16³).
  - **Built (far terrain from the seed, 2026-12-08, see `FarView.cs`, `FarTerrain.cs`):** you see what the eye would: the whole world, out to its far side (up to about 23 km corner to corner), limited only by the haze of a clear day (about 50 km of visibility, so a ridge 5 km off is softened and one 15 km off is pale blue).
    - Rings of square tiles round the viewer, each twice as coarse and twice as wide as the one inside: 1 m detail out to about 128 m, 2 m to 256 m, and so on to 256 m detail at 32 km. Detail falls off as fast as things shrink on screen, so every ring looks about as sharp (a quad stays within a few pixels).
    - Each point takes the land's broad height (no caves, overhangs or metre-scale roughness), the colour of its top block (averaged from the block's texture), forest canopy standing over it (darker, pines higher up), and the sea, lakes and rivers as water.
    - Where real chunks are drawn, the far terrain is cut away, per chunk and only at the heights the chunks cover. So it fills in exactly what they don't: the land beyond, land still loading, and valleys far below a mountain top.
    - Built on a background thread of its own at low priority, never holding up the chunks. About 460 tiles; the whole view is ready about 13 s after start on a busy 4-core machine, and it keeps up with moving at 100 m/s. Its main-thread cost is under 0.1 ms a frame.
    - **Far forests are the real trees** (2026-12-08): the same trees the chunks will grow, in the same places, drawn in blocks that coarsen with distance: 1 m blocks out to about 256 m, then 2 m, 4 m, and 8 m blocks out to about 2 km (a block is log if the trunk fills it, leaf if leaves fill enough of it). Past that, where a tree is a pixel or two, the ground under forests is shaded canopy that rises to treetop height.
    - **The hand-off is soft:** over the last 44 m before the render distance (212–252 m at the default 256 m, `--render-distance=metres`) the chunks dissolve out and the far terrain in, pixel by pixel in a fine dither (never both, never a seam), and the same between the block trees and the canopy at 1.5–1.95 km. The far ground is drawn with the same block textures as the near ground, so the two meet without a change of colour.
    - **Edits and builds show from afar** (2026-12-08, see `FarEdits.cs`, `NetSession.FarEdits.cs`): the server sums up every chunk column players have changed, a second after the changes there settle (and the whole save on loading): the ground as it is now at each metre (pits, flattened hills), and every block that touches the air and is wood, leaves, or different from what the seed made (builds). Everyone gets them, joining players too. The long view draws those columns from them instead of the seed: the ground follows it, a felled tree is gone, a planted one stands, and a build shows as its blocks (coarsening with distance like the trees). Only the tiles over a changed column are rebuilt. `--demo-far-build` puts a tower, a clearing and a pit past the render distance.
    - Not yet: what lies past the world's edge (it's drawn as open sky, until the round-world questions are settled).

### Vertical layers (numbers are a draft)

Y = 0 is sea level. Blocks are 1 m.

| Layer | Range (draft) | Contents |
|---|---|---|
| **Thin air** | about 320 to 640 | Air density falls with height: balloons lift less and propellers push less, so airships get a natural ceiling instead of an invisible wall. It also affects players (see below). |
| **Air** | surface to about 320 | Normal sky; clouds and weather |
| **Surface** | top 3–6 blocks of terrain, up to about 200 on mountains | Dirt, sand, gravel, clay, snow, surface minerals |
| **Stone** | surface down to about −160 | **The largest layer.** Common and mid-tier ores, caves, aquifers |
| **Deepslate** | about −160 to −256 | Harder to mine, rarer and deeper ores, bigger and more dangerous caves. Blends gradually with stone at the boundary. |
| **Bedrock** | −256 (a few uneven blocks) | Unbreakable floor |

Empty air costs no memory (empty chunks aren't stored), so the tall sky is free.

**Thin air and players (gentle, not "Tough as Nails")**
1. **Cold first** (from about 320). Mild effects, such as hunger draining a bit faster and slightly slower movement. Warm clothing, a fire or a heated cabin removes them. It never kills you on its own.
2. **Then thin breath** (higher, about 450 and up). The underwater air-bubble meter appears, but drains **more slowly than underwater**, and gets faster the higher you go. When it runs out you take damage, as when drowning. Descending refills it.
- **Later solutions:** breathing gear (tanks), and **sealed, pressurized cabins** on airships. These use the gas simulation: a sealed room filled with air stays breathable.

### Fluids and gases (volume-based, data-driven)

Minecraft's water is "source" based: one source block makes endless flowing blocks, and gases don't exist. Here, both liquids and gases are **real amounts that flow and are conserved**.

**Definitions (data-driven, mod-friendly).** Each fluid or gas is a data definition, for example:
- density: what floats on what, and whether a gas rises or sinks
- viscosity: how fast it spreads (lava is slow, water is fast)
- temperature
- flammability and toxicity
- phase changes: water boils to steam, steam condenses to water, lava cools to stone
- effects on creatures: drowning, burning, suffocation

**Liquids**
- Each cell stores a liquid type and an amount (for example 0–1000 mB).
- Liquids fall, spread sideways and level out, conserving volume. You can't copy water from nothing.
- The surface is drawn smooth at its real height, so a half-full cell looks half full.
- Flow has direction and speed, which can drive water wheels and push items, boats and players.

**Gases**
- Each cell holds a small amount of gas (with a cap on gas types per cell to keep memory sane).
- Gases spread, mix and drift by density: hot air and lift gases rise, heavy toxic gases pool in caves and pits.
- Pressure builds in sealed rooms, which matters for machines and danger (gas explosions, suffocation in mines).
- **Airships:** balloons are sealed volumes filled with lift gas or hot air. Lift comes from how much gas is in them and its density, so a leak means you sink.
- Drawn as volumetric fog, tint or particles, by density.

**Simulation on a public server**
- Only **active** cells are simulated. Settled water and still air sleep until something disturbs them, so a calm ocean costs nothing.
- A fixed budget of fluid updates per tick, spread over loaded areas, so one huge flood can't stall the server.
- Clients get batched cell changes at a lower rate and smooth the surface between updates.
- Big bodies of water (oceans, deep lakes) behave as reservoirs: draining from them barely lowers them. This keeps oceans stable and cheap.

**Machines and fluids**
- Pipes, pumps, tanks and valves form an abstract **network** (as in Create). Fluid inside pipes isn't simulated cell by cell; it joins the world simulation only where it enters or leaves the network.
- Boilers turn water into steam for steam engines; this is a natural mid-tier power source.

**Renewable water (a simple water cycle)**
- **Springs:** generated in the world (hillsides, caves) and add water slowly, forever. They're a reason to build near one, and they feed rivers and lakes.
- **Rain:** fills open containers (barrels, cisterns, open tanks) and slowly tops up lakes and rivers toward their natural level. It doesn't add water to every cell, which would be too expensive and would flood everything.
- **Evaporation:** small leftover puddles slowly dry up, so spilled water doesn't stay forever. Big bodies of water don't evaporate.
- **Machines (later tiers):** pumps from reservoirs, and condensers that turn steam back into water, so a closed steam loop loses little.

**Floating:** boats and other build grids float through buoyancy from their hull volume against the water level. Hulls are watertight (flooding could come later).

**Built so far (liquids; rules changed 2026-12-10 to Minecraft-like with additions)**
- Water and lava are data (`FluidType`: steps between spreads, reach, drag, swimming, density, colour, glow, reactions). A cell holds a source, or flowing liquid at level 1–7 (falling or not), with a *natural* flag, packed with its fluid in 16 bits beside the block; chunks save it by fluid name (save format 7; format 6 amounts are converted).
- The server simulates (`FluidSimulation`), 20 steps a second, only active cells, at most 30,000 a step. Flowing liquid falls straight down, and on solid ground or a pool spreads sideways one level weaker a block (water 7 blocks every 4th step, lava 3 every 20th), towards the nearest drop within 4 blocks. Take the source away and the flow dries up.
- **Natural water is endless, placed water is finite.** Seas, lakes, rivers and deep lava are generated as natural sources: buckets never drain them, and a flowing cell between two natural sources becomes one (digging a trench from the sea fills it). Placed water never multiplies.
- **Pressure (placed water):** a placed source with air under it falls; an open cell joined to placed sources standing higher takes the highest one. A heap settles to a pool, and water rises up the far arm of a U-bend to its level (siphons, water towers). Water is moved, never made.
- **Currents** (`FluidFlow`): flowing liquid runs down its levels and hard towards drops (2.5 m/s), falling water drops at 6 m/s, river water runs along the river's course at 1.2 m/s, seas and lakes are still. Players are pushed by it; machines will read it.
- **Natural fluids beyond water and lava** (2026-12-10), all endless where generated and with a bucket each: *crude oil* pools on deep cave floors 20–80 m over the bottom (floats on water, thick); *brine* fills lakes in hot dry country (dense, you float higher); *mud* fills many lakes in warm wet lowland (slow, reach 2, drags); *hot spring water* fills some mountain and cold-country lakes. A lake is one kind, picked by the climate on a 128 m grid; rivers stay water. Textures are placeholders (flat colours); uses (refining, salt, clay, heat) come with machines.
- Lava touching water sets: basalt from a lava source, cobblestone from flowing lava. A block placed into a liquid replaces it; the liquid round it reflows.
- Clients get every cell that changed, a message per chunk, ten times a second. Untouched seas come from the seed like the terrain.
- Drawn apart from the terrain, a mesh per chunk: each top corner the average of the cells around it, so streams slope; water shows what's behind it with reds fading first, and deep water goes dark blue; lava glows under a moving crust.
- Players swim like in Minecraft (sink slowly, Space up and bob at the surface, Shift down, Ctrl-sprint with the head under to swim fast where you look, climb out over a bank), wade slowly through lava, are pushed along by streams, and see the liquid's colour with their eyes under. Buckets scoop up a source block and pour one (creative buckets never empty).
- Items and block bodies float by their material's buoyancy times the liquid's density, with drag: logs and planks float, stone sinks slowly.
- Not yet: springs and rain, pressure in natural water, flow pushing block bodies and items, drowning and burning (no health yet), gases.

### Base engine systems

The foundations everything else is built on:

| System | Purpose |
|---|---|
| **Registries** | Every type of content (blocks, items, fluids, gases, creatures, biomes, sounds…) registered by namespaced ID |
| **Tags** | Groups of registered things, defined in data and extendable by mods |
| **Events and hooks** | Announce and allow cancelling game actions, for mods, plugins and internal systems |
| **Tick scheduler** | Fixed server tick, scheduled updates ("check this block in 10 ticks"), and **random ticks** for slow world changes (crops growing, leaves decaying, ice melting) |
| **Neighbor updates** | When a cell changes, its neighbors are told, so fluids, supports, machines and signals react |
| **Lighting** | Sunlight and block light per cell; affects visuals and monster spawning (details open) |
| **Signals** | Logic and control signals, Minecraft's redstone (levers, buttons, sensors, links) for controlling machines and vehicles (design open) |
| **Capabilities** | Shared interfaces such as "holds items", "holds fluid", "takes or gives rotation", "takes or gives signal", so any machine from any mod connects to any other |
| **Inventories and containers** | Item stacks, slots, server-synced container screens |
| **Recipes and loot tables** | Data-driven, with recipe types per machine |
| **Pathfinding** | For creatures, across terrain and through build grids (doors, stairs, other angles) |
| **Persistence** | Region files, versioned data, migrations, autosave, backups |
| **Networking** | Server-authoritative messages, interest management, compression |
| **Input** | Rebindable controls, keyboard and mouse first, controller later |
| **UI framework** | HUD, inventories, machine screens, menus, chat |
| **Audio** | Data-driven sound events, positional audio, the user's own sounds |
| **Commands and permissions** | Admin and player commands, operator levels, plugin commands |
| **Settings and configuration** | Client settings, server config, world settings |
| **Localization** | All text by translation key |
| **Debug and profiling** | Debug overlay, logs, performance counters, crash reports |

### Player
- Third-person and first-person camera. Movement: walk, sprint, sneak, jump, swim, climb. Sprinting drains hunger faster (no stamina bar).
- **Health is Minecraft-style:** 20 points shown as 10 hearts, a fixed maximum, and armor reduces damage.
- **Hunger is Minecraft-style:** a hunger bar (10 drumsticks) plus hidden saturation. Health regenerates while the bar is nearly full, sprinting and fighting drain it faster, and an empty bar causes starvation damage.
- **Buffs on top:** besides filling hunger, some meals **and drinks** give temporary buffs (for example regeneration, resistance, speed, or mining speed). Better cooking gives better buffs. Clean water, tea, juice and others are drinks in this system. There's no thirst meter and no dying of thirst.
- Inventory, hotbar, equipment slots
- **Inventory feel is Minecraft's** (9-slot hotbar, 27 main slots, the same mouse handling: take/put/half/one, drag to split, shift-click, double-click to gather, number-key swap), plus a sort button and locked slots. Stack size is set per item. Item stacks carry named components (durability, names, fluids, mod data).
- **Dropped items are physical:** small, low-detail models (block items are little cubes, other items will be their pixel icon with depth) that tumble, roll and settle. Bigger stacks show as a small pile. Items that settle next to each other merge. Walking within 1.5 m picks them up, with a short pull. They despawn after 5 minutes, blinking first.
- **Physgun (creative tool, built 2026-12-08, see `NetSession.Physgun.cs`):** like Garry's Mod's. Hold the left button on a block body or a dropped item to pick it up and carry it at a distance, whatever it weighs; the wheel pulls it in or pushes it out, E with the mouse turns it. Let go and it flies on with the speed it had. The right button freezes it in the air (saved with the world); R unfreezes what you aim at. The server picks the target and steers it every tick, and everyone sees the beam. Carried bodies take no impact damage from being steered (`--physics-checks=physgun`).
- Experience points (used for later progression, such as enchanting or upgrades, to be designed)
- **Death:** as in Minecraft, you drop your inventory and lose experience, then respawn. A server option, "keep inventory", turns that off.

### Gathering and building
- Break blocks with tools; tool tier sets what you can mine
- **Block physics is a focus** (decided with the user on 2026-12-04, after first postponing it as too janky). The rule is Valve's: what feels right beats what is realistic. Every loose group of blocks becomes a **sub-world**: its own grid that falls, collides with other sub-worlds, can be mined and built on, can be ridden while it moves, and stays a sub-world when it comes to rest. Players, items and sand weigh on bodies and push them, but their own movement stays on grid collision (see **Physics model** below). Built in phases, each tested for feel:
  1. Stability and feel (done): the material library, merged collision boxes, settle assist (damp, then sleep within about half a second of slowing down), 1.5 × gravity for bodies, tuned Jolt settings, ground colliders around moving bodies. Felled trees fall freely from a small nudge (a hinge at the cut was tried and the user preferred the free fall).
  2. Sub-world core: a chunked local grid per body, meshed and collided per 16³ section, edits sent as deltas.
  3. Mining and building on sub-worlds.
  4. Riding moving sub-worlds smoothly, in multiplayer too.
  5. Impact damage that builds up and spreads like a crater, in bodies and in the ground they land on, between sub-worlds by momentum, shown as cracks and saved, with dust from hard hits (done, see **Physics model**); still to come: falling trees crashing through other crowns, camera shake.
  6. Structural stress: joints between blocks have strength and torsion resistance (a joint is as strong as its weaker block). Standing builds already break under their own weight past simple per-material limits (done, see **Physics model**); still to come: strong forces (impacts, later machines and ropes) snapping a structure at its weakest section, with creaks and grinds as it nears the limit.
- **Material physics library** (`src/Core/Physics`): every block has a physical material. A material sets density, friction, bounce, impact threshold and toughness, damage spread, whether it shatters, its sound, joint strength, torsion resistance, brittleness, stress sound, and, ready for later systems, flammability, ignitability, heat and electrical conductivity, heat capacity and buoyancy. All tuning lives there.
- **Trees are their own shapes.** Logs and leaves are meshed apart from the ground (their own mesh group), so trunks never melt into the terrain. Logs are crisp square posts and leaves are crisp cubes whose transparent texture pixels are see-through, so a crown's look comes from its leaf texture. (Smooth crowns, chunky crowns and sculpted low-poly lumps were all tried and rejected.)
- **Grown trees (decided 2026-12-05, after the user pointed at the Dynamic Trees mod as the idea).** Trees are grown branch by branch from each tree's seed (`TreeGrowth`), oaks low and pines high. Wood is log cells with a *shape*: a thickness from 1/8 m to a whole block, stored per cell (saved and sent like rotation). A branch cell is drawn, collided with and aimed at as a beam that thick, with arms to the wood it joins (at the thinner of the two widths) and roots down into the ground (`Branches`). Thickness comes from what a branch carries (the pipe model: about √ of the twigs beyond it), so trunks taper into limbs and twigs on their own; the trunk's foot is a whole block, with surface roots on oaks. Oaks: short thick trunk, 3–5 crooked limbs spreading wide, splitting near the ends, a lumpy dome of leaf clumps. Pines: tall bare trunk, a dead stub or two, short up-swept whorls high up ending in flat needle tufts. Wood is bark all round (no cut rings at elbows and twig tips). Thin wood breaks fast and drops a stick; thick wood drops a log. F8 grows an oak where you aim (Shift+F8 a pine). The old saved-design system (F7, `assets/trees`) was removed. Growing trees from saplings over time is for later.
- **Trees are felled as a whole and drop logs.** Cutting a natural log brings down everything beyond it that no longer stands on the ground (wood joined face to face, as branches grow), with its crown: cut the trunk and the tree falls, cut a limb and only the limb does. A felled tree collides on its thicker wood; twigs and leaves are only aimed at. It tips away from the player as one rigid body, and when it lands or is caught on something it bursts into leaves and drops its logs. Placed logs never fall this way (builds follow the ground rule below). Leaves left hanging after a fell wait for leaf decay.
- **Terrain and builds are separate grids.** The world's terrain grid is fixed and axis-aligned. That's what you mine, and placing dirt or stone back goes into it. Building blocks (planks, logs, machines and so on) go into **build grids**, which can face any direction.
- **Choosing a build's angle.** The first block of a new build starts a new build grid. Its rotation is set by a placement mode:
  - **Cardinal:** snaps to N, E, S, W (lines up with the world)
  - **Eight directions:** the cardinal directions plus the 45° diagonals
  - **Free:** any angle, in fine steps (for example 5°) or fully free
  - **Align to existing:** matches a nearby build's grid
  Every block after that snaps to that build's grid, so building stays as precise as Minecraft whatever the angle.
- Blocks come in shapes (full, slab, stair, slope, pillar) and rotate within their build grid.
- **Block rotation (done for full blocks).** Each block type says how it turns: not at all (dirt, stone, planks, leaves), along an axis (logs lie along the face you place them against, rings on the ends), horizontally (a furnace or chest turns its front toward you) or any of six ways (a machine points its top at you). The rotation is a small number stored per block, only in chunks that have turned blocks, and textures turn with it.
- **Builds meeting terrain:** build blocks may overlap the terrain, so a house sits naturally on a slope (as in Valheim), with no flattening needed.
- **Several grids together:** two builds at different angles can touch and visually join (for example a 45° tower on a straight wall), but each is its own grid. Builds facing the same way that touch merge automatically into one grid.
- **Machines across grids:** shafts and gears connect inside one grid. To connect grids at different angles (or a ship to the ground), use flexible connectors: chains, belts, universal joints. This is part of "more freedom than Create".
- **Ground connection, plus simple load limits.** Nothing collapses at random. The first rule: a build grid must be connected to the ground. That means touching or overlapping the terrain, or connected through other builds that do. The second: each joint holds only so much (see **Physics model** below), so a beam can only reach so far out.
  - When a block is removed, the server checks whether the pieces next to it still reach the ground.
  - A piece that no longer does detaches **in one piece** and falls as a sub-world. How much it survives the landing is up to its materials (see the material library): a beam of planks dropped a few blocks lands intact, while leaves shred.
  - A ghost outline remains at its original position. Players can lift the fallen piece and snap it back into place.
  - **Lifting depends on weight.** A player can carry a light piece by hand. Heavier pieces need help: several players, or machines such as a crane, pulley or contraption. This ties directly into the Create and Aeronautics systems.
  - Contraptions and vehicles are exempt, because they are already separate moving bodies.
  - **Griefing:** vanilla doesn't protect builds, so anyone can drop anyone's build, as in Minecraft. Protection (land claims and similar) is left to server plugins or mods, so the server needs hooks that let a plugin allow or block a block edit.
  - Server safety: the connectivity check is bounded (for example, a few thousand blocks). If the limit is reached, the build counts as grounded, so no one can freeze a server with a huge build.

- **Physics model (decided 2026-12-07).** Server-authoritative throughout.
  - **Loose bodies** are fully Newtonian (Jolt). Mass, centre of mass and inertia come from the cells: each cell adds its material's density (a branch by its share of the cell) and its own cube inertia, and the body is placed at its centre of mass and turned to its principal axes (`Core.Physics.MassProperties`). An L-shaped piece tips the way its weight says, and a stone-and-plank beam spins about its heavy end. Poses and saves stay in the cell frame.
  - **Players, items and sand** are two-way but simplified: their own movement stays on grid collision, but they weigh on bodies and push them (`Core.Physics.Weights`: a player 70 kg, a block item 5 % of its block, other items 1 kg). A player standing on a body presses it with their weight and strikes it on landing; walking into one pushes it, up to a set force, so a plank gives way and a stone slab doesn't. Items resting on a body press it and ride it. Falling sand strikes a body with its momentum when it lands on it.
  - **Standing builds** follow two rules: connected to the ground, and joint limits (`Core.World.StructureLimits`). Placed blocks form a tree of joints grown from natural ground, standing first (a post carries straight down for free), then sideways or hanging. A sideways joint bends under the weight beyond it times its lever, against the material's `Bending`; a hanging joint is pulled by the weight below it, against `Tension` (the weaker of the two blocks counts). Past that, the piece beyond the root-most failing joint falls as one body. A bare plank beam reaches about seven blocks, stone about four, dirt two; a load on the end of a beam that held can break it. Natural ground and loose sand never count as build.
  - **Impacts** (`Core.Physics.ImpactDamage`), decided 2026-12-07: two things meeting push on each other equally. The blow is the moving body's change of momentum at the contact, shared by its cells touching, and they met at the speed that, shared out by both masses, makes that change. Each cell's hit is the blow over its own mass, never more than that meeting speed, so a stone block hits a light pane far harder than the pane hits it, and leaves never dent stone. The weaker side gives first: if the blow breaks it, the other feels only what breaking it took, so a stone dart punches through glass unharmed and a boulder digs into dirt instead of smashing. Past the material's `ImpactThreshold` a hit is damage, spreading to blocks within its `Spread` (fading with distance) and adding up over hits; past its `Toughness` the block breaks. The same rules hold between a body and the ground (whose blocks are knocked out, dropping as if mined) and between two bodies (both are hurt, the pair worked out once per step). A cell reached from several contacts in one step takes the hardest, not the sum. Damage shows as cracks that run further the closer a block is to breaking, on the ground and on bodies (they move with them), at most 512 at once; it is saved with the world (`items.json`). Hits over 6 m/s throw up dust in the colours of both. `--demo-impact` shows it.
  - **Machines:** a Create-style kinetic network (speed and stress along shafts), later.
  - **Fluids:** cell-based (see Fluids above).
  - **Checks:** `--physics-checks[=names]` runs scripted scenes headless (seesaws, inertia against the engine, tipping, spinning, player and item weight, pushing, landing, sand impacts, overhangs and loads, a tree fall), prints `CHECK name: PASS/FAIL` for each and exits with the number that failed. Run it after any physics change.

### Crafting, cooking and farming
- **Crafting uses grids,** the classic way: a small 2×2 grid in the inventory and a 3×3 grid at the workbench. Recipes can be shaped (the arrangement matters) or shapeless. They are data-driven and accept tags (for example "any planks"). The recipes are our own, not copies of Minecraft's.
- Other crafting stations (forge and so on), with upgrades
- Cooking: campfire, then cooking stations; meals combine ingredients
- Farming: tilled soil, seeds, growth stages over time, later automated by machines

### Creatures and combat
- Passive animals for food and leather
- Hostile monsters per biome, with stronger ones at night
- Melee and ranged weapons, shields for blocking. Combat costs hunger, not stamina.
- Bosses gate each tier, and the final boss is the endgame

### Mechanical power (Create-like)
- Rotational power network: sources (water wheel, windmill, hand crank, later engines), shafts, gears, gearboxes
- Speed and stress capacity: each source supplies stress capacity, and each machine consumes some
- Machines: millstone, saw, press, mixer, fan, drill, deployer, belts, funnels, chutes
- "More freedom than Create": consider free-length shafts, chains and belts between any two points, and custom gear ratios

### Contraptions and vehicles (Aeronautics-like)
- A group of blocks attached to a "bearing", "piston" or "assembler" becomes a contraption with its own local grid
- Mass and center of mass come from block materials
- Movers: wheels (carts), sails and propellers (boats), balloons and envelopes plus propellers (airships)
- Players can stand and walk on moving contraptions, which is hard and important in multiplayer
- Controls: seat plus helm or controller block

### Multi-block machines

Big machines are **built**, not placed as one item (unlike Rust and most survival games). You construct them from parts, and they form into one working machine.

- **Two kinds:**
  - **Fixed-pattern:** a defined shape, such as a blast furnace made of 3×3×3 firebrick with a controller block.
  - **Scalable:** the shape is flexible and size matters, such as boilers, tanks, windmill sails or balloons. Bigger means more capacity or power (as with Create's boilers and tanks).
- **Patterns are data, using tags,** so "any block in `#base:firebricks`" is accepted and mods can add materials or whole new multi-blocks.
- **Forming:** when the structure is complete and valid, it forms into one machine. Its parts can merge into a single model and gain a shared screen and inventory. Breaking any part unforms it and nothing is lost.
- **Helpful building:** the controller (or a manual or blueprint) shows a ghost preview of the required shape and highlights missing or wrong parts.
- **Works in any build grid,** at any angle, and on contraptions, so a forge can run on an airship.
- **Connects through capabilities:** item, fluid, rotation and signal ports on chosen parts of the structure.
- **No freezing at chunk borders.** In Aeronautics, ships stop until the chunks ahead load. Here:
  - **Load ahead along the path:** moving vehicles request chunks in their direction of travel, further ahead the faster they go, at higher priority than idle areas.
  - **Skip empty sky:** chunks entirely above the highest possible terrain are known to be empty without generating anything, so high-flying ships need almost nothing loaded.
  - **Fallback collision:** if a chunk isn't ready yet, the server uses the world generator's terrain shape directly (cheap, no full chunk needed) for collision, so the vehicle keeps moving instead of stopping.
  - **Clients never wait:** the ship keeps moving on screen, and the long-view LOD terrain fills the view until detailed chunks arrive.
  - **Last resort only:** if a vehicle truly outruns everything (for example, a very fast ship on a weak server), it slows down smoothly rather than freezing.

---

## 4. Progression outline (first pass, to be refined)

| Tier | Biome | Key materials | Unlocks | Gate |
|---|---|---|---|---|
| 0 | Meadows | Wood, stone, flint | Hand tools, campfire, basic shelter | none |
| 1 | Forest and hills | Copper, clay | Workbench, water wheel, shafts, millstone | Boss 1 |
| 2 | Swamp and lowlands | Iron, rubber or resin | Belts, saws, carts and rail, farming automation | Boss 2 |
| 3 | Coast and islands | Brass, canvas | Boats, propellers, presses, mixers | Boss 3 |
| 4 | Mountains | Steel, gas or lift crystal | Balloons, airships, engines | Boss 4 |
| 5 | Sky or deep lands | Endgame materials | Advanced machines, endgame gear | Final boss |

Every tier follows the same loop: **explore → find new material → build new tools and machines → reach the next area**. Vehicles are both a reward and a requirement (you need a boat for the islands and an airship for the sky).

---

## 5. Development phases

Each phase ends in a **playable build** that you test and give feedback on.

### Phase 0: Setup
- Godot project, folder structure, version control (git)
- Debug tools: FPS counter, chunk borders, coordinates, a console
- **Done when:** the project opens, runs, and is committed.

### Phase 1: World foundation
- Chunked voxel data, seeded generation, crisp terrain meshing
- Dedicated (headless) server and client from the first day
- Chunk streaming around the player, threaded generation
- Player controller (walk, jump, sprint, camera)
- Mine and place blocks
- Two players connect via listen server and see each other's changes
- **Done when:** two players can walk the same world, dig, and build, with no visible hitches.

### Phase 2: Survival loop
- [x] Inventory, hotbar, item drops, pickup
- [x] Trees, break times, crafting grid (2 × 2 in the inventory, 3 × 3 at a workbench) and first recipes
- Tools and tiers, more stations and recipes
- Day/night cycle, health, hunger, food buffs
- [x] Saving and loading
- **Done when:** you can start with nothing, build a shelter and survive a day.

### Phase 3: Threats
- Creature AI (wander, chase, attack, flee), spawning rules
- Combat, weapons, armor
- First biome's monsters and Boss 1
- **Done when:** night is dangerous and Boss 1 is beatable.

### Phase 4: Machines
- Rotational network, stress system, shafts, gears, water wheel
- Millstone, saw, belts, funnels
- **Done when:** you can build a working ore-processing line with friends.

### Phase 5: Contraptions and vehicles
- Contraption assembly (rotating bearing, then free bodies)
- Players riding and walking on contraptions in multiplayer
- Carts, then boats, then airships
- **Done when:** a group of friends can build an airship together and fly it.

### Phase 6: Content and progression
- Remaining biomes, materials, bosses, final boss
- Points of interest and dungeons
- Balance pass across all tiers

### Long-view LOD (fits anywhere after Phase 1)
- [x] Client-side far-terrain rings from the seed (2026-12-08)
- [x] Server summaries of changed areas: edits, builds and felled trees seen from afar (2026-12-08)
- **Done when:** you can see mountains several kilometers away without losing frame rate.

### Phase 7: Polish
- Art pass, audio (your sounds), UI, settings, menus
- Dedicated server build, performance work
- Playtests and an Early Access-ready build

---

## 6. Biggest risks

| Risk | Mitigation |
|---|---|
| **Moving contraptions in multiplayer** (sync, players on moving ships) | Prototype early and in isolation. It's the riskiest system, so build a small test during Phase 1–2 to find problems early. |
| **Fluid and gas simulation cost** (floods, gas leaks on a busy server) | Simulate only active cells, under a fixed per-tick budget. Oceans are reservoirs. Test with a big flood and gas leak early in Phase 2. |
| **Rotated build grids** (collision, many small grids, players walking between grids) | Same system as contraptions, so the early contraption test covers it too. Merge same-facing grids automatically, to keep their count low. |
| **Voxel performance** | Written in C#, with meshing and generation on worker threads and memory-friendly data layouts. |
| **Scope**, since a solo project can go on forever | Every phase is playable. Cut features, not quality. |
| **Art for a non-blocky look** | Choose a stylized low-poly direction that's achievable solo (Valheim's low-res textures plus good lighting and fog). |

---

## 7. Decisions and open questions

### Decided
- [x] **Setting:** none. Like Minecraft, the world simply exists, and players bring their own meaning.
- [x] **Player count:** as many as a server can handle; public servers, like Minecraft.
- [x] **Death penalty:** drop inventory and lose experience, with a "keep inventory" server option.
- [x] **Block size:** 1 m; two blocks = player height.
- [x] **Voxel engine:** our own.
- [x] **Art direction:** pixel-art textures made by the user.
- [x] **Structural integrity:** no random collapse. Builds must be connected to the ground, and joints have simple per-material limits on overhang and load (decided 2026-12-07); a piece that comes loose falls intact and can be lifted back into its original place (see section 3).

- [x] **Build angles:** builds can face any direction (cardinal, 45°, free). Each build has its own rotated grid, separate from the terrain grid.
- [x] **Griefing:** vanilla allows it. Protection is for server plugins or mods.

- [x] **Fluids and gases:** volume-based, conserved, data-driven simulation, not source blocks.
- [x] **Health:** Minecraft-style, 20 points (10 hearts), fixed maximum, with armor.
- [x] **Hunger:** Minecraft hunger bar with saturation, regeneration and starvation. Meals and drinks can also give buffs.
- [x] **World shape:** finite and flat underneath (no true sphere), with wrap-ready coordinates and a floating origin from day one.
- [x] **Vertical layers:** thin air, air, surface, stone (largest), deepslate, bedrock. Heights are a draft in section 3.
- [x] **Stamina:** none. Hunger is the only limit on sprinting and fighting, as in Minecraft.
- [x] **Thirst:** no separate meter. Drinks are part of the food buff system.
- [x] **Crafting:** grids (2×2 in the inventory, 3×3 at the workbench), shaped and shapeless, data-driven with tags.
- [x] **Renewable water:** springs, rain into containers and lakes, evaporation of puddles, and condensers.

- [x] **Capabilities:** shared interfaces (items, fluid, rotation, signal and so on) so all machines, including modded ones, connect.
- [x] **Multi-block machines:** big machines are built from parts and form into one machine (fixed-pattern and scalable), data-driven with tags.
- [x] **Architecture:** modular and tag-driven; the base game is a mod; namespaced IDs; versioned saves with migrations.

### Open
- [ ] **Lighting:** how dark caves and nights get, colored light, whether monsters spawn only in darkness.
- [ ] **Signal system name:** needs an iconic name of its own, as "redstone" is. It's called `signal` in code until then; IDs are namespaced, so renaming later is easy.
- [ ] **Signal complexity:** simple on/off and strength, or something more?
- [ ] **Round world details (later):** world size, whether east–west wrapping is on, polar ice caps, latitude-based climate, curved-horizon shader.
- [ ] **Modding and plugins:** "vanilla" implies mods. How much official mod support do we want, and when? (The data-driven content and server edit hooks already point that way.)
- [ ] **Story:** why is there a final boss? (Later.)
- [ ] **Name of the game:** the user is choosing; no rush.
