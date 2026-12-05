using System.Numerics;
using Automs.Core.Content;
using Automs.Core.Ids;

namespace Automs.Core.World.Generation;

/// <summary>
/// Grows tree designs in cells, shaped after the real trees:
/// <list type="bullet">
/// <item><b>Oak</b> (English oak): a short, thick trunk flaring into roots; a few heavy, crooked
/// limbs spreading out low; a broad, lumpy dome of leaves, often wider than tall, that hides most
/// of the branches.</item>
/// <item><b>Pine</b>: mostly the classic cone: a straight trunk with whorls of drooping
/// branches all the way down, longest at the bottom, each hung with a tier of needles, narrowing
/// to a pointed spire. Some are old Scots pines instead: a tall bare trunk with a few dead stubs
/// and up-swept branches ending in tufts, carrying a flat-topped crown high up.</item>
/// </list>
/// Deterministic for a seed.
/// </summary>
/// <remarks>
/// Used once, offline (<c>--make-tree-designs</c>), to make the designs in <c>assets/trees</c>; the
/// world then grows those files, so changing this code never changes existing worlds. Units are
/// cells (4 per metre); the trunk stands on the middle of cell (0, 0, 0).
/// </remarks>
public static class TreeGrowth
{
    /// <summary>How an oak grows, in cells.</summary>
    public sealed record OakShape(
        float TrunkHeight,   // to where the limbs leave it
        float TrunkRadius,   // at the base, above the root flare
        int Limbs,           // main limbs
        float LimbLength,
        float LimbRise,      // how steeply limbs climb: 0 flat, 1 straight up
        float Clump);        // leaf clump radius at the twigs

    /// <summary>How a pine grows, in cells.</summary>
    public sealed record PineShape(
        float Height,
        float TrunkRadius,
        float CrownStart,    // where the living branches begin, as a share of the height
        float BranchLength,  // the longest branches
        bool Conical);       // a cone of drooping tiers down to near the ground; otherwise a flat-topped crown up high

    /// <summary>Every design <c>--make-tree-designs</c> writes, by file name.</summary>
    public static IEnumerable<(string Name, TreeDesign Design)> All()
    {
        yield return ("oak_1", Oak(11, new OakShape(11, 2.6f, 4, 17, 0.42f, 6.5f)));
        yield return ("oak_2", Oak(23, new OakShape(13, 2.4f, 3, 15, 0.55f, 6.0f)));
        yield return ("oak_3", Oak(37, new OakShape(9, 3.0f, 5, 19, 0.3f, 6.5f)));
        yield return ("oak_4", Oak(41, new OakShape(8, 1.6f, 3, 11, 0.5f, 5.0f)));
        yield return ("oak_5", Oak(59, new OakShape(10, 2.8f, 4, 18, 0.36f, 6.5f)));
        yield return ("pine_1", Pine(13, new PineShape(48, 1.8f, 0.1f, 15, true)));
        yield return ("pine_2", Pine(29, new PineShape(60, 2.1f, 0.12f, 17, true)));
        yield return ("pine_3", Pine(43, new PineShape(34, 1.4f, 0.1f, 12, true)));
        yield return ("pine_4", Pine(61, new PineShape(56, 1.9f, 0.62f, 13, false)));
    }

    public static TreeDesign Oak(int seed, OakShape shape)
    {
        var tree = new Builder(seed, BaseBlocks.OakLogId, BaseBlocks.OakLeavesId);
        var random = tree.Random;

        // The trunk: short and stout, leaning a little, slightly crooked, flaring into roots.
        var lean = Builder.Horizontal(random.NextSingle() * MathF.Tau) * (0.06f + 0.08f * random.NextSingle());
        var mid = Base + (Vector3.UnitY + lean) * (shape.TrunkHeight * 0.5f) + tree.Jitter(0.6f) with { Y = 0 };
        var top = mid + (Vector3.UnitY + lean * 1.5f) * (shape.TrunkHeight * 0.5f);
        tree.Roots(shape.TrunkRadius, 4 + random.Next(2));
        tree.Limb(Base, mid, shape.TrunkRadius, shape.TrunkRadius * 0.9f, trunk: true);
        tree.Limb(mid, top, shape.TrunkRadius * 0.9f, shape.TrunkRadius * 0.8f, trunk: true);

        // Heavy limbs spreading out low from the top of the trunk, each zigzagging and forking
        // into the dome. One carries on more steeply up the middle.
        var start = random.NextSingle() * MathF.Tau;
        for (var i = 0; i < shape.Limbs; i++)
        {
            var angle = start + i * MathF.Tau / shape.Limbs + (random.NextSingle() - 0.5f) * 0.8f;
            var rise = Math.Clamp(shape.LimbRise + (random.NextSingle() - 0.5f) * 0.2f, 0.12f, 0.9f);
            var direction = Vector3.Normalize(Builder.Horizontal(angle) * (1 - rise) + Vector3.UnitY * rise);
            var from = Vector3.Lerp(mid, top, 0.55f + 0.45f * random.NextSingle());
            tree.Branch(from, direction, shape.LimbLength * (0.85f + 0.3f * random.NextSingle()), shape.TrunkRadius * 0.62f,
                forks: 3, crooked: 0.42f, upward: 0.16f, clump: shape.Clump);
        }
        tree.Branch(top, Vector3.Normalize(Vector3.UnitY * 2 + lean), shape.LimbLength * 0.6f, shape.TrunkRadius * 0.55f,
            forks: 2, crooked: 0.35f, upward: 0.1f, clump: shape.Clump);
        return tree.Design(TreeDesign.Oak);
    }

    public static TreeDesign Pine(int seed, PineShape shape)
    {
        var tree = new Builder(seed, BaseBlocks.PineLogId, BaseBlocks.PineLeavesId);
        var random = tree.Random;

        // The trunk: tall and straight, with a gentle sway, tapering to the top.
        var sway = Builder.Horizontal(random.NextSingle() * MathF.Tau) * 0.05f;
        var mid = Base + (Vector3.UnitY + sway) * (shape.Height * 0.55f);
        var top = mid + (Vector3.UnitY - sway) * (shape.Height * 0.45f);
        tree.Roots(shape.TrunkRadius, 3);
        tree.Limb(Base, mid, shape.TrunkRadius, shape.TrunkRadius * 0.7f, trunk: true);
        tree.Limb(mid, top, shape.TrunkRadius * 0.7f, 0.6f, trunk: true);
        Vector3 TrunkAt(float y) => y <= mid.Y ? Vector3.Lerp(Base, mid, y / mid.Y) : Vector3.Lerp(mid, top, (y - mid.Y) / (top.Y - mid.Y));

        var crown = shape.Height * shape.CrownStart;
        var turn = random.NextSingle() * MathF.Tau;
        if (shape.Conical)
        {
            // Whorls of drooping branches, longest at the bottom, each hung with a tier of needles.
            for (var y = crown; y < shape.Height - 4; y += 2.6f + random.NextSingle() * 1.2f)
            {
                var u = (y - crown) / (shape.Height - crown); // 0 at the lowest whorl, 1 at the top
                var count = 5 + random.Next(3);
                turn += 0.5f + random.NextSingle() * 0.5f;
                for (var i = 0; i < count; i++)
                {
                    var angle = turn + i * MathF.Tau / count + (random.NextSingle() - 0.5f) * 0.4f;
                    var length = 2f + shape.BranchLength * (1 - u) * (0.9f + 0.2f * random.NextSingle());
                    tree.Bough(TrunkAt(y), Builder.Horizontal(angle), length);
                }
            }
            // The spire: needles closing in around the top of the trunk to a point.
            for (var dy = -6; dy <= 4; dy++)
                tree.Needles(top + Vector3.UnitY * dy, Math.Max(0.6f, 2.4f - (dy + 6) * 0.2f), 0.7f, 0.7f);
            return tree.Design(TreeDesign.Pine);
        }

        // Dead stubs on the bare trunk, where lower branches fell off.
        for (var i = 0; i < 3 + random.Next(3); i++)
        {
            var y = crown * (0.35f + 0.6f * random.NextSingle());
            var at = TrunkAt(y);
            tree.Limb(at, at + Vector3.Normalize(Builder.Horizontal(random.NextSingle() * MathF.Tau) + Vector3.UnitY * 0.1f) * (shape.TrunkRadius + 1.5f + random.NextSingle() * 1.5f), 0.75f, 0.75f);
        }

        // Whorls of up-swept branches through the crown, each ending in tufts of needles: a
        // rounded, flat-topped crown, widest a third of the way up.
        for (var y = crown; y < shape.Height - 3; y += 3.5f + random.NextSingle() * 2.5f)
        {
            var u = (y - crown) / (shape.Height - crown);
            var reach = MathF.Sin(MathF.PI * MathF.Min(1, 0.35f + u * 0.8f)) * (1 - u * 0.35f);
            var count = 3 + random.Next(2);
            turn += 1.1f + random.NextSingle();
            for (var i = 0; i < count; i++)
            {
                var angle = turn + i * MathF.Tau / count + (random.NextSingle() - 0.5f) * 0.9f;
                var rise = 0.3f + 0.25f * random.NextSingle();
                var direction = Vector3.Normalize(Builder.Horizontal(angle) * (1 - rise) + Vector3.UnitY * rise);
                var length = 2.5f + shape.BranchLength * reach * (0.75f + 0.45f * random.NextSingle());
                tree.PineBranch(TrunkAt(y + random.NextSingle() * 1.5f), direction, length);
            }
        }

        // The leading shoot: a tuft at the very top.
        tree.Tuft(top + Vector3.UnitY * 0.5f, 2.6f, 2.4f);
        return tree.Design(TreeDesign.Pine);
    }

    /// <summary>The middle of cell (0, 0, 0)'s floor: where the trunk stands.</summary>
    private static readonly Vector3 Base = new(0.5f, 0, 0.5f);

    private sealed class Builder(int seed, ResourceId log, ResourceId leaves)
    {
        /// <summary>Leaves deeper inside a crown than this (in cells from open air) are never seen, so they're left out.</summary>
        private const int LeafDepth = 3;

        private readonly Dictionary<(int X, int Y, int Z), (bool Log, byte Rotation)> _cells = [];
        private readonly ulong _noiseSeed = (ulong)seed * 0x9E3779B97F4A7C15UL;

        public Random Random { get; } = new(seed);

        public static Vector3 Horizontal(float angle) => new(MathF.Cos(angle), 0, MathF.Sin(angle));

        public Vector3 Jitter(float amount) =>
            new Vector3(Random.NextSingle() - 0.5f, Random.NextSingle() - 0.5f, Random.NextSingle() - 0.5f) * (2 * amount);

        /// <summary>
        /// An oak branch: crooked pieces from <paramref name="from"/>, thinning as it goes, forking
        /// <paramref name="forks"/> more times. The last two levels carry clumps of leaves along
        /// them and at their ends, which grow together into the crown.
        /// </summary>
        public void Branch(Vector3 from, Vector3 direction, float length, float radius, int forks, float crooked, float upward, float clump)
        {
            var pieces = Math.Max(2, (int)(length / 3.5f));
            var at = from;
            var r = radius;
            for (var i = 0; i < pieces; i++)
            {
                // Oak limbs zigzag: each piece turns a little, and they reach for the light.
                direction = Vector3.Normalize(direction + Jitter(crooked) + Vector3.UnitY * upward);
                var next = at + direction * (length / pieces);
                var nextR = r * 0.88f;
                Limb(at, next, r, nextR);
                if (forks <= 1 && i > 0)
                    Clump(next, clump * 0.75f);
                at = next;
                r = nextR;
            }

            if (forks <= 0 || length < 4)
            {
                Clump(at, clump);
                return;
            }
            var children = 2 + (Random.NextSingle() < 0.45f ? 1 : 0);
            var around = Random.NextSingle() * MathF.Tau;
            var side = Perpendicular(direction);
            for (var i = 0; i < children; i++)
            {
                var axis = Vector3.Transform(side, Quaternion.CreateFromAxisAngle(direction, around + i * MathF.Tau / children));
                var child = Vector3.Transform(direction, Quaternion.CreateFromAxisAngle(axis, 0.35f + Random.NextSingle() * 0.4f));
                Branch(at, child, length * (0.6f + Random.NextSingle() * 0.15f), r * 0.75f, forks - 1, crooked, upward, clump);
            }
        }

        /// <summary>
        /// A pine branch: out from the trunk, curving up towards its end, forking into a few short
        /// shoots, each with a tuft of needles standing up on it.
        /// </summary>
        public void PineBranch(Vector3 from, Vector3 direction, float length)
        {
            var bend = Vector3.Normalize(direction + Vector3.UnitY * 0.45f + Jitter(0.2f));
            var mid = from + direction * (length * 0.6f);
            var end = mid + bend * (length * 0.4f);
            Limb(from, mid, 0.9f, 0.8f);
            Limb(mid, end, 0.8f, 0.75f);
            const float size = 3.2f;
            var shoots = length < 6 ? 1 : 2 + Random.Next(2);
            for (var i = 0; i < shoots; i++)
            {
                var shoot = Vector3.Normalize(bend + Jitter(0.6f) + Vector3.UnitY * 0.25f);
                var tip = end + shoot * (1.5f + Random.NextSingle() * 2);
                Limb(end, tip, 0.75f, 0.75f);
                Tuft(tip, size, size * 0.75f);
            }
        }

        /// <summary>A bough of a conical pine: nearly level, drooping towards its tip, with a tier of needles hanging along it.</summary>
        public void Bough(Vector3 from, Vector3 out_, float length)
        {
            var direction = Vector3.Normalize(out_ + Vector3.UnitY * (0.08f + Random.NextSingle() * 0.08f));
            var mid = from + direction * (length * 0.55f) + Jitter(0.3f);
            var end = mid + Vector3.Normalize(direction - Vector3.UnitY * 0.4f) * (length * 0.45f);
            Limb(from, mid, 0.85f, 0.75f);
            Limb(mid, end, 0.75f, 0.75f);
            var steps = (int)(length * 1.5f) + 2;
            for (var i = 1; i <= steps; i++)
            {
                var t = i / (float)steps;
                var p = t < 0.55f ? Vector3.Lerp(from, mid, t / 0.55f) : Vector3.Lerp(mid, end, (t - 0.55f) / 0.45f);
                Needles(p, 2.4f - 1.1f * t, 1.6f - 0.6f * t, 0.8f);
            }
        }

        /// <summary>A pad of needles around a point on a bough: <paramref name="radius"/> across, hanging <paramref name="hang"/> below and <paramref name="above"/> above.</summary>
        public void Needles(Vector3 center, float radius, float hang, float above)
        {
            for (var y = (int)MathF.Floor(center.Y - hang - 1); y <= (int)MathF.Ceiling(center.Y + above); y++)
            for (var z = (int)MathF.Floor(center.Z - radius - 1); z <= (int)MathF.Ceiling(center.Z + radius); z++)
            for (var x = (int)MathF.Floor(center.X - radius - 1); x <= (int)MathF.Ceiling(center.X + radius); x++)
            {
                var c = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - center;
                var flat = (c.X * c.X + c.Z * c.Z) / (radius * radius);
                var height = c.Y < 0 ? -c.Y / hang : c.Y / above;
                var d = flat + height * height;
                if (d > 1 || d > 0.7f + 0.5f * Noise(x, y, z, 2.5f) || Hash(x, y, z, 5) < 0.06f)
                    continue;
                Leaf(x, y, z);
            }
        }

        /// <summary>A tuft of pine needles: a flattish, ragged clump sitting on a shoot, more above it than below.</summary>
        public void Tuft(Vector3 at, float radius, float height)
        {
            var center = at + Vector3.UnitY * (height * 0.25f);
            var r = (int)MathF.Ceiling(radius) + 1;
            var h = (int)MathF.Ceiling(height) + 1;
            for (var y = (int)center.Y - h; y <= (int)center.Y + h; y++)
            for (var z = (int)center.Z - r; z <= (int)center.Z + r; z++)
            for (var x = (int)center.X - r; x <= (int)center.X + r; x++)
            {
                var c = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - center;
                var vertical = c.Y < 0 ? height * 0.6f : height;
                var d = MathF.Sqrt((c.X * c.X + c.Z * c.Z) / (radius * radius) + c.Y * c.Y / (vertical * vertical));
                if (d > 0.7f + 0.45f * Noise(x, y, z, 2f) || (d > 0.45f && Hash(x, y, z, 7) < 0.3f * d))
                    continue;
                Leaf(x, y, z);
            }
        }

        /// <summary>A lumpy clump of oak leaves around a twig, flatter underneath.</summary>
        public void Clump(Vector3 at, float radius)
        {
            radius *= 0.8f + 0.35f * Random.NextSingle();
            var center = at + new Vector3(0, radius * 0.3f, 0) + Jitter(radius * 0.25f);
            var r = (int)MathF.Ceiling(radius) + 2;
            for (var y = (int)center.Y - r; y <= (int)center.Y + r; y++)
            for (var z = (int)center.Z - r; z <= (int)center.Z + r; z++)
            for (var x = (int)center.X - r; x <= (int)center.X + r; x++)
            {
                var c = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - center;
                var vertical = c.Y < 0 ? radius * 0.6f : radius * 0.85f;
                var d = MathF.Sqrt((c.X * c.X + c.Z * c.Z) / (radius * radius) + c.Y * c.Y / (vertical * vertical));
                // Lumps from a coarse noise, with loose cells towards the outside.
                if (d > 0.7f + 0.45f * Noise(x, y, z, 3.5f) || (d > 0.6f && Hash(x, y, z, 3) < 0.3f * d))
                    continue;
                Leaf(x, y, z);
            }
        }

        /// <summary>Roots: a flare at the foot of the trunk, and buttresses spreading out over the ground.</summary>
        public void Roots(float trunkRadius, int count)
        {
            Limb(Base, Base + Vector3.UnitY * 3, trunkRadius + 1.2f, trunkRadius, trunk: true);
            var start = Random.NextSingle() * MathF.Tau;
            for (var i = 0; i < count; i++)
            {
                var angle = start + i * MathF.Tau / count + (Random.NextSingle() - 0.5f) * 0.6f;
                Limb(Base + Vector3.UnitY * 3, Base + Horizontal(angle) * (trunkRadius + 2.5f + Random.NextSingle() * 2), trunkRadius * 0.5f, 0.75f);
            }
        }

        /// <summary>
        /// Logs along a straight piece from <paramref name="a"/> to <paramref name="b"/>, its radius
        /// going from <paramref name="ra"/> to <paramref name="rb"/>. The trunk stands up (rings on
        /// its ends, so a stump shows them); branches have bark all round (<see cref="BlockRotations.Branch"/>).
        /// </summary>
        public void Limb(Vector3 a, Vector3 b, float ra, float rb, bool trunk = false)
        {
            // At least thick enough that a thin branch stays one unbroken line of cells.
            ra = Math.Max(ra, 0.75f);
            rb = Math.Max(rb, 0.75f);
            var ab = b - a;
            var rotation = trunk ? (byte)0 : BlockRotations.Branch;
            var r = Math.Max(ra, rb);
            var min = Vector3.Min(a, b) - new Vector3(r + 1);
            var max = Vector3.Max(a, b) + new Vector3(r + 1);
            var lengthSquared = Math.Max(ab.LengthSquared(), 1e-6f);
            for (var y = (int)MathF.Floor(min.Y); y <= (int)MathF.Ceiling(max.Y); y++)
            for (var z = (int)MathF.Floor(min.Z); z <= (int)MathF.Ceiling(max.Z); z++)
            for (var x = (int)MathF.Floor(min.X); x <= (int)MathF.Ceiling(max.X); x++)
            {
                var c = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f);
                var t = Math.Clamp(Vector3.Dot(c - a, ab) / lengthSquared, 0, 1);
                if (Vector3.Distance(c, a + ab * t) <= ra + (rb - ra) * t)
                    Log(x, y, z, rotation);
            }
        }

        private void Log(int x, int y, int z, byte rotation)
        {
            if (y < 0)
                return;
            // The first log in a cell keeps it (the trunk keeps standing where limbs leave it).
            if (!_cells.TryGetValue((x, y, z), out var cell) || !cell.Log)
                _cells[(x, y, z)] = (true, rotation);
        }

        private void Leaf(int x, int y, int z)
        {
            if (y >= 0)
                _cells.TryAdd((x, y, z), (false, 0));
        }

        public TreeDesign Design(string grows)
        {
            // Leave out leaves buried deep in the crown: how far each is from open air, by steps.
            var depth = new Dictionary<(int X, int Y, int Z), int>();
            var queue = new Queue<(int X, int Y, int Z)>();
            ReadOnlySpan<(int, int, int)> steps = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];
            foreach (var (pos, cell) in _cells)
            {
                if (cell.Log)
                    continue;
                foreach (var (dx, dy, dz) in steps)
                    if (!_cells.ContainsKey((pos.X + dx, pos.Y + dy, pos.Z + dz)))
                    {
                        depth[pos] = 1;
                        queue.Enqueue(pos);
                        break;
                    }
            }
            while (queue.Count > 0)
            {
                var pos = queue.Dequeue();
                foreach (var (dx, dy, dz) in steps)
                {
                    var next = (pos.X + dx, pos.Y + dy, pos.Z + dz);
                    if (_cells.TryGetValue(next, out var cell) && !cell.Log && !depth.ContainsKey(next))
                    {
                        depth[next] = depth[pos] + 1;
                        queue.Enqueue(next);
                    }
                }
            }
            return new TreeDesign("", grows, _cells
                .Where(c => c.Value.Log || depth.GetValueOrDefault(c.Key, int.MaxValue) <= LeafDepth)
                .Select(c => new TreeDesignBlock(c.Key.X, c.Key.Y, c.Key.Z, c.Value.Log ? log : leaves, c.Value.Rotation))
                .OrderBy(b => b.Block.ToString()).ThenBy(b => b.Y).ThenBy(b => b.Z).ThenBy(b => b.X)
                .ToList(), TreeDesign.CellScale);
        }

        private static Vector3 Perpendicular(Vector3 v) =>
            Vector3.Normalize(Vector3.Cross(v, Math.Abs(v.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));

        private float Hash(int x, int y, int z, ulong salt) => (float)Hashing.Random01(_noiseSeed, x, y, z, salt);

        /// <summary>Smooth value noise in [0, 1), with features about <paramref name="size"/> cells across.</summary>
        private float Noise(int x, int y, int z, float size)
        {
            float fx = (x + 0.5f) / size, fy = (y + 0.5f) / size, fz = (z + 0.5f) / size;
            int ix = (int)MathF.Floor(fx), iy = (int)MathF.Floor(fy), iz = (int)MathF.Floor(fz);
            float tx = Smooth(fx - ix), ty = Smooth(fy - iy), tz = Smooth(fz - iz);
            float Corner(int dx, int dy, int dz) => Hash(ix + dx, iy + dy, iz + dz, 11);
            float Lerp(float a, float b, float t) => a + (b - a) * t;
            return Lerp(
                Lerp(Lerp(Corner(0, 0, 0), Corner(1, 0, 0), tx), Lerp(Corner(0, 1, 0), Corner(1, 1, 0), tx), ty),
                Lerp(Lerp(Corner(0, 0, 1), Corner(1, 0, 1), tx), Lerp(Corner(0, 1, 1), Corner(1, 1, 1), tx), ty), tz);
        }

        private static float Smooth(float t) => t * t * (3 - 2 * t);
    }
}
