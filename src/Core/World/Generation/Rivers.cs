using System.Collections.Concurrent;

namespace Automs.Core.World.Generation;

/// <summary>
/// Rivers: networks that run downhill from springs in the hills to the sea.
/// </summary>
/// <remarks>
/// <para><b>Routing.</b> The land is sampled every <see cref="RiverNode"/> metres (a little jittered,
/// so the courses aren't on a grid). From each point a river goes to the lowest point around it
/// that is lower, looking further out (up to four steps) where it lies in a hollow; where there is
/// none, or the way out crosses a rim too high to cut, the river is given up. Where it goes next
/// depends only on the point, so two rivers that meet run on together: tributaries join.</para>
/// <para><b>Springs</b> are scattered over the uplands and mountains; a river is kept only if it
/// reaches the sea within <see cref="MaxRiverLength"/> metres. Each spring brings a little water,
/// and small streams (not routed one by one) bring more all along; below a junction the river
/// carries what all its springs bring. So it widens and deepens downstream: from 4 m across at a
/// spring to about 10 m near the sea, and up to 16 m where big rivers join.</para>
/// <para><b>The water's surface</b> never rises downstream: along each river it follows the land
/// a metre and a half down, and where the land rises it keeps its level and cuts through (a
/// gorge). Along a reach it is sampled every two metres, so where the land drops off a cliff or a
/// terrace edge the surface drops at once: a waterfall, with a deep pool dug at its foot.</para>
/// <para><b>The channel</b> is cut flat-bottomed to the river's depth, with banks two metres over
/// the water (levees where the land beside is lower), in a valley whose sides rise back to the
/// land. Courses meander: distances are measured on slowly warped ground.</para>
/// <para>Rivers are found for a square <see cref="RiverRegion"/> metres across at a time, from all
/// the springs that could reach it, so any chunk anywhere sees the same rivers.</para>
/// <para>Generation only lays the river down; the fluid simulation makes it flow (see
/// <see cref="Fluids.FluidSimulation"/>), so it can be dammed and diverted.</para>
/// </remarks>
public sealed partial class TerrainGenerator
{
    /// <summary>Metres between the points rivers are routed over.</summary>
    private const double RiverNode = 32;

    private const int RiverRegionNodes = 32;

    /// <summary>Rivers are worked out a square this many metres across at a time.</summary>
    private const double RiverRegion = RiverNode * RiverRegionNodes;

    /// <summary>The longest a river runs from its spring to the sea (metres).</summary>
    private const double MaxRiverLength = 2800;

    /// <summary>Regions around one that springs are looked for in (enough for the longest river).</summary>
    private const int RiverReach = 3;

    /// <summary>The farthest a river shapes the land from its line (metres): channel, valley and levees.</summary>
    private const double RiverInfluence = 140;

    /// <summary>How far under the land a river's surface runs (metres).</summary>
    private const double Freeboard = 1.5;

    /// <summary>The chance that a routing point in the hills holds a spring.</summary>
    private const double SpringChance = 1.0 / 110;

    private PerlinNoise _riverWarp = null!;
    private readonly ConcurrentDictionary<(int, int), double> _nodeHeights = new();
    private readonly ConcurrentDictionary<(int, int), (int, int)?> _nodeNext = new();
    private readonly ConcurrentDictionary<(int, int), RiverPath[]> _springs = new();
    private readonly ConcurrentDictionary<(int, int), RiverMap> _riverMaps = new();

    /// <summary>A river from its spring to the sea: the routing points it passes and how much water its spring brings.</summary>
    private sealed record RiverPath((int I, int J)[] Nodes, double Water);

    /// <summary>What the rivers do to one column.</summary>
    private readonly record struct RiverHere(double Meters, double Water, float DirX, float DirZ, bool Spring, double Calm, bool Near, double CavesBelow);

    /// <summary>Where water in one column of a river comes from and goes, for the fluid simulation.</summary>
    /// <param name="Level">The water's generated surface (the top cell that holds water).</param>
    /// <param name="Bed">The channel's floor (the top solid cell).</param>
    /// <param name="DirX">Which way it runs (a unit vector).</param>
    /// <param name="Spring">Whether a spring feeds it here.</param>
    public readonly record struct RiverWater(int Level, int Bed, float DirX, float DirZ, bool Spring);

    private void CreateRiverNoise(long seed) => _riverWarp = new PerlinNoise(Hashing.Derive(seed, 26));

    /// <summary>The river water in a column, if a river runs there (cells in).</summary>
    public RiverWater? RiverAt(int x, int z)
    {
        var relief = ReliefAt(x, z);
        if (!relief.River || double.IsNaN(relief.Lake))
            return null;
        return new RiverWater((int)relief.Lake, (int)Math.Floor(relief.Height), relief.RiverDirX, relief.RiverDirZ, relief.Spring);
    }

    /// <summary>Whether a river may run within <paramref name="distance"/> cells of a column (cheap; errs towards yes).</summary>
    public bool RiversNear(int x, int z, int distance) =>
        RiverNear(x * (double)Grid.CellSize, z * (double)Grid.CellSize, distance * (double)Grid.CellSize);

    // ---------------------------------------------------------------- routing

    /// <summary>Where a routing point lies (metres): the middle of its square, jittered.</summary>
    private (double X, double Z) NodePosition(int i, int j)
    {
        var state = Hash(_seed ^ 0x51DE, i, 0, j);
        var jx = Unit(ref state) - 0.5;
        var jz = Unit(ref state) - 0.5;
        return ((i + 0.5 + jx * 0.5) * RiverNode, (j + 0.5 + jz * 0.5) * RiverNode);
    }

    /// <summary>The land's height at a routing point (metres over the sea).</summary>
    private double NodeHeight(int i, int j)
    {
        if (_nodeHeights.TryGetValue((i, j), out var known))
            return known;
        var (x, z) = NodePosition(i, j);
        var h = LandMeters(x, z);
        if (_nodeHeights.Count > 1_000_000)
            _nodeHeights.Clear(); // only a cache
        _nodeHeights[(i, j)] = h;
        return h;
    }

    private double LandMeters(double mx, double mz) =>
        Land((int)Math.Floor(mx / Grid.CellSize), (int)Math.Floor(mz / Grid.CellSize)).Meters;

    /// <summary>Where a river at this point goes next: null at the sea, or where it's caught in a hollow.</summary>
    private (int, int)? NextNode(int i, int j)
    {
        if (_nodeNext.TryGetValue((i, j), out var known))
            return known;
        var result = FindNext(i, j);
        if (_nodeNext.Count > 1_000_000)
            _nodeNext.Clear();
        _nodeNext[(i, j)] = result;
        return result;
    }

    private (int, int)? FindNext(int i, int j)
    {
        var here = NodeHeight(i, j);
        if (here < -1)
            return null; // the sea
        for (var r = 1; r <= 4; r++)
        {
            // The steepest way down (not just the lowest point: the corners are farther off).
            (int, int)? best = null;
            var bestSlope = 0.0;
            for (var dj = -r; dj <= r; dj++)
            for (var di = -r; di <= r; di++)
            {
                if (Math.Max(Math.Abs(di), Math.Abs(dj)) != r)
                    continue;
                var h = NodeHeight(i + di, j + dj);
                var slope = (here - h) / Math.Sqrt(di * di + dj * dj);
                if (h < here && slope > bestSlope)
                    (best, bestSlope) = ((i + di, j + dj), slope);
            }
            if (best is not { } next)
                continue;
            // The way there: no rim more than a gorge's depth over the water.
            var (ax, az) = NodePosition(i, j);
            var (bx, bz) = NodePosition(next.Item1, next.Item2);
            var steps = 2 * r + 1;
            for (var k = 1; k < steps; k++)
            {
                var t = (double)k / steps;
                if (LandMeters(ax + (bx - ax) * t, az + (bz - az) * t) > here + 16)
                    return null;
            }
            return next;
        }
        return null;
    }

    /// <summary>The rivers that rise in one region (worked out once).</summary>
    private RiverPath[] SpringsIn(int ri, int rj) => _springs.TryGetValue((ri, rj), out var known) ? known : _springs.GetOrAdd((ri, rj), key =>
    {
        var paths = new List<RiverPath>();
        for (var j = key.Item2 * RiverRegionNodes; j < (key.Item2 + 1) * RiverRegionNodes; j++)
        for (var i = key.Item1 * RiverRegionNodes; i < (key.Item1 + 1) * RiverRegionNodes; i++)
        {
            var state = Hash(_seed ^ 0x5281, i, 0, j);
            if (Unit(ref state) >= SpringChance)
                continue;
            var h = NodeHeight(i, j);
            if (h < 22 || h > 160)
                continue; // springs rise in the hills, not on the plains or the peaks
            var nodes = new List<(int, int)> { (i, j) };
            var length = 0.0;
            var at = (i, j);
            while (NextNode(at.Item1, at.Item2) is { } next)
            {
                var (ax, az) = NodePosition(at.Item1, at.Item2);
                var (bx, bz) = NodePosition(next.Item1, next.Item2);
                length += Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
                if (length > MaxRiverLength)
                    break;
                nodes.Add(next);
                at = next;
            }
            if (NodeHeight(at.Item1, at.Item2) >= -1 || length > MaxRiverLength || nodes.Count < 6)
                continue; // never gets to the sea (or too short to be a river)
            paths.Add(new RiverPath(nodes.ToArray(), 0.7 + 0.6 * Unit(ref state)));
        }
        return paths.ToArray();
    });

    // ---------------------------------------------------------------- one region's rivers

    /// <summary>One reach of a river, between two routing points, and the land it runs through.</summary>
    private sealed class RiverEdge
    {
        public double AX, AZ, BX, BZ;
        public double SurfaceA, SurfaceB; // metres over the sea
        public double Half, Depth, Valley; // metres
        public bool Spring;
        public float DirX, DirZ;
        public double[] Surface = [], Pool = [];
    }

    /// <summary>The reaches that come near one region, and an index of them by 32 m tile.</summary>
    private sealed class RiverMap
    {
        public double X0, Z0;
        public int Tiles;
        public List<RiverEdge>[] ByTile = [];
    }

    private const double RiverTile = 32;

    private RiverMap MapOf(int ri, int rj) =>
        _riverMaps.TryGetValue((ri, rj), out var known) ? known : _riverMaps.GetOrAdd((ri, rj), key => BuildMap(key.Item1, key.Item2));

    private RiverMap BuildMap(int ri, int rj)
    {
        double x0 = ri * RiverRegion - RiverInfluence, z0 = rj * RiverRegion - RiverInfluence;
        double x1 = (ri + 1) * RiverRegion + RiverInfluence, z1 = (rj + 1) * RiverRegion + RiverInfluence;

        // Every river that could come here, with how much water passes each point and the
        // surface's height there (the lowest any river through it brings).
        var water = new Dictionary<(int, int), double>();
        var surface = new Dictionary<(int, int), double>();
        var next = new Dictionary<(int, int), (int, int)>();
        var springs = new HashSet<(int, int)>();
        var fed = new HashSet<(int, int)>(); // points some river runs into
        for (var sj = rj - RiverReach; sj <= rj + RiverReach; sj++)
        for (var si = ri - RiverReach; si <= ri + RiverReach; si++)
            foreach (var path in SpringsIn(si, sj))
            {
                springs.Add(path.Nodes[0]);
                var run = double.MaxValue;
                for (var k = 0; k < path.Nodes.Length; k++)
                {
                    var node = path.Nodes[k];
                    // Small streams join all along (not routed one by one): a river carries more the farther it has come.
                    water[node] = water.GetValueOrDefault(node) + path.Water * (1 + k * RiverNode * 1.15 / 700);
                    run = Math.Min(run, NodeHeight(node.I, node.J) - Freeboard);
                    surface[node] = Math.Min(surface.GetValueOrDefault(node, double.MaxValue), run);
                    if (k + 1 < path.Nodes.Length)
                    {
                        next[node] = path.Nodes[k + 1];
                        fed.Add(path.Nodes[k + 1]);
                    }
                }
            }

        var map = new RiverMap { X0 = x0, Z0 = z0, Tiles = (int)Math.Ceiling((x1 - x0) / RiverTile) };
        map.ByTile = new List<RiverEdge>[map.Tiles * map.Tiles];
        foreach (var (a, b) in next)
        {
            var (ax, az) = NodePosition(a.Item1, a.Item2);
            var (bx, bz) = NodePosition(b.Item1, b.Item2);
            if (Math.Max(ax, bx) < x0 || Math.Min(ax, bx) > x1 || Math.Max(az, bz) < z0 || Math.Min(az, bz) > z1)
                continue;
            var flow = water[a];
            var width = Math.Clamp(4 + 4 * (Math.Sqrt(flow) - 1), 4, 16);
            var length = Math.Max(1e-6, Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az)));
            var edge = new RiverEdge
            {
                AX = ax, AZ = az, BX = bx, BZ = bz,
                SurfaceA = surface[a], SurfaceB = Math.Min(surface[a], surface[b]),
                Half = width / 2, Depth = Math.Clamp(1.4 + 0.5 * Math.Sqrt(flow), 2, 4), Valley = 20 + 3 * width,
                Spring = springs.Contains(a) && !fed.Contains(a),
                DirX = (float)((bx - ax) / length), DirZ = (float)((bz - az) / length),
            };
            Profile(edge, length);
            var reach = edge.Half + edge.Valley + 20;
            int t0 = Math.Max(0, (int)((Math.Min(ax, bx) - reach - x0) / RiverTile)), t1 = Math.Min(map.Tiles - 1, (int)((Math.Max(ax, bx) + reach - x0) / RiverTile));
            int u0 = Math.Max(0, (int)((Math.Min(az, bz) - reach - z0) / RiverTile)), u1 = Math.Min(map.Tiles - 1, (int)((Math.Max(az, bz) + reach - z0) / RiverTile));
            for (var u = u0; u <= u1; u++)
            for (var t = t0; t <= t1; t++)
                (map.ByTile[t + u * map.Tiles] ??= []).Add(edge);
        }
        return map;
    }

    /// <summary>
    /// The water's surface along a reach, every two metres: the land a metre and a half down, but
    /// never rising, from the level at its start to the level at its end. Where it drops off steeply,
    /// a plunge pool.
    /// </summary>
    private void Profile(RiverEdge edge, double length)
    {
        var n = Math.Max(2, (int)Math.Ceiling(length / 2));
        var surface = new double[n + 1];
        var pool = new double[n + 1];
        var run = edge.SurfaceA;
        for (var i = 0; i <= n; i++)
        {
            var t = (double)i / n;
            var ground = i == 0 ? run : LandMeters(edge.AX + (edge.BX - edge.AX) * t, edge.AZ + (edge.BZ - edge.AZ) * t) - Freeboard;
            run = Math.Min(run, Math.Clamp(ground, edge.SurfaceB, edge.SurfaceA));
            surface[i] = i == n ? edge.SurfaceB : run;
        }
        for (var i = 2; i <= n; i++)
            if (surface[i - 2] - surface[i] > 2.5)
                for (var k = i; k <= Math.Min(n, i + 4); k++)
                    pool[k] = Math.Max(pool[k], 2);
        edge.Surface = surface;
        edge.Pool = pool;
    }

    // ---------------------------------------------------------------- one column

    /// <summary>The land at a column after the rivers have shaped it (metres in and out).</summary>
    private RiverHere Rivers(double mx, double mz, double meters)
    {
        var none = new RiverHere(meters, double.NaN, 0, 0, false, 1, false, double.MaxValue);
        var map = MapOf((int)Math.Floor(mx / RiverRegion), (int)Math.Floor(mz / RiverRegion));
        int t = (int)((mx - map.X0) / RiverTile), u = (int)((mz - map.Z0) / RiverTile);
        if ((uint)t >= (uint)map.Tiles || (uint)u >= (uint)map.Tiles || map.ByTile[t + u * map.Tiles] is not { } edges)
            return none;

        // Meanders: distances on warped ground.
        var px = mx + 9 * _riverWarp.Fbm2(mx / 90, mz / 90, 2);
        var pz = mz + 9 * _riverWarp.Fbm2(mx / 90 + 50, mz / 90 - 30, 2);

        // In a channel, its bed (the lowest, where two meet). Elsewhere the valleys cut the land
        // down, but never under any river's banks: two metres over its water right beside it,
        // sloping away (a levee where the land is lower).
        var channel = double.MaxValue;
        var valley = meters;
        var levee = double.MinValue;
        RiverEdge? chosen = null;
        double chosenWater = double.NaN;
        var calm = 1.0;
        var near = false;
        var cavesBelow = double.MaxValue;
        var spring = false;
        foreach (var e in edges)
        {
            double dx = e.BX - e.AX, dz = e.BZ - e.AZ;
            var lengthSq = dx * dx + dz * dz;
            var along = lengthSq < 1e-9 ? 0 : Math.Clamp(((px - e.AX) * dx + (pz - e.AZ) * dz) / lengthSq, 0, 1);
            double cx = e.AX + dx * along - px, cz = e.AZ + dz * along - pz;
            var d = Math.Sqrt(cx * cx + cz * cz);
            if (d > e.Half + e.Valley + 16)
                continue;

            var f = along * (e.Surface.Length - 1);
            var i = Math.Min((int)f, e.Surface.Length - 2);
            var s = e.Surface[i] + (e.Surface[i + 1] - e.Surface[i]) * (f - i);
            var pool = e.Pool[i] + (e.Pool[i + 1] - e.Pool[i]) * (f - i);
            var level = Math.Floor(s * Grid.CellsPerMeter) / Grid.CellsPerMeter; // the top cell holding water
            // The banks stand over the water a few metres upstream too (in rapids it drops a metre a metre).
            var back = Math.Max(0, f - 4 / Math.Max(1e-6, Math.Sqrt(lengthSq)) * (e.Surface.Length - 1));
            var kb = Math.Min((int)back, e.Surface.Length - 2);
            var upstream = back <= 0 ? e.SurfaceA : e.Surface[kb] + (e.Surface[kb + 1] - e.Surface[kb]) * (back - kb);
            var bank = Math.Floor(upstream * Grid.CellsPerMeter) / Grid.CellsPerMeter + 2;
            if (d < e.Half)
            {
                // In the channel: flat-bottomed, a little deeper in the middle, deep under a fall.
                var q = d / e.Half;
                var ground = level - Math.Max(1, e.Depth * Math.Sqrt(1 - q * q)) - pool * (1 - q);
                // At the lip of each drop, a sill a cell under the water: every reach is a pool, and
                // only its top spills on, as a river runs in pools and drops (and dammed, keeps its pools).
                var ahead = Math.Min(e.Surface.Length - 1.0, f + 2.5 / Math.Max(1e-6, Math.Sqrt(lengthSq)) * (e.Surface.Length - 1));
                var k = Math.Min((int)ahead, e.Surface.Length - 2);
                var sAhead = e.Surface[k] + (e.Surface[k + 1] - e.Surface[k]) * (ahead - k);
                if (Math.Floor(sAhead * Grid.CellsPerMeter) / Grid.CellsPerMeter < level)
                    ground = Math.Max(ground, level - 1.0 / Grid.CellsPerMeter);
                if (ground < channel)
                {
                    channel = ground;
                    chosen = e;
                    chosenWater = level;
                    spring = e.Spring && along <= 0;
                }
            }
            else
            {
                if (meters > bank)
                    valley = Math.Min(valley, bank + (meters - bank) * SmoothStep(e.Half, e.Half + e.Valley, d));
                levee = Math.Max(levee, bank - Math.Max(0, d - e.Half - 3) * 0.5);
            }
            calm = Math.Min(calm, SmoothStep(e.Half + 3, e.Half + 18, d));
            if (d < e.Half + 25)
            {
                near = true;
                cavesBelow = Math.Min(cavesBelow, level - e.Depth - pool - 16);
            }
        }
        if (chosen is null)
            return none with { Meters = Math.Max(valley, levee), Calm = calm, Near = near, CavesBelow = cavesBelow };
        return new RiverHere(channel, chosenWater, chosen.DirX, chosen.DirZ, spring, calm, near, cavesBelow);
    }

    /// <summary>Whether a river runs within this many metres of a point (lakes keep away from them).</summary>
    private bool RiverNear(double mx, double mz, double distance)
    {
        var map = MapOf((int)Math.Floor(mx / RiverRegion), (int)Math.Floor(mz / RiverRegion));
        int t0 = (int)((mx - distance - map.X0) / RiverTile), t1 = (int)((mx + distance - map.X0) / RiverTile);
        int u0 = (int)((mz - distance - map.Z0) / RiverTile), u1 = (int)((mz + distance - map.Z0) / RiverTile);
        for (var u = Math.Max(0, u0); u <= Math.Min(map.Tiles - 1, u1); u++)
        for (var t = Math.Max(0, t0); t <= Math.Min(map.Tiles - 1, t1); t++)
            if (map.ByTile[t + u * map.Tiles] is { } edges)
                foreach (var e in edges)
                {
                    double dx = e.BX - e.AX, dz = e.BZ - e.AZ;
                    var lengthSq = dx * dx + dz * dz;
                    var along = lengthSq < 1e-9 ? 0 : Math.Clamp(((mx - e.AX) * dx + (mz - e.AZ) * dz) / lengthSq, 0, 1);
                    double cx = e.AX + dx * along - mx, cz = e.AZ + dz * along - mz;
                    if (cx * cx + cz * cz < (distance + e.Half + e.Valley) * (distance + e.Half + e.Valley))
                        return true;
                }
        return false;
    }
}
