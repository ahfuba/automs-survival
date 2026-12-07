using Automs.Core.Content;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Game.Audio;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Sand (anything that <see cref="BlockType.Falls"/>) with nothing directly under it drops
/// straight down, a whole column of cells at once, and lands back into the grid as soon as it
/// touches something: no physics body, so it never rocks or creeps. A landing column comes apart
/// cell by cell, and a cell that could tip off an edge (<see cref="LooseSoil.Slide"/>) slides
/// over and falls on, so sand heaps up in one-cell steps instead of standing in columns.
/// </summary>
/// <remarks>
/// The server decides: it watches edits, takes falling columns out of the world, moves them and
/// puts them back. Clients only draw the same fall, ending it when the server's landing arrives.
/// Positions are in cells; the scene is in metres (<see cref="Cells"/>).
/// </remarks>
public sealed partial class FallingSand : Node3D
{
    /// <summary>Heavy, like the block bodies (1.5 g), in m/s².</summary>
    private const float Gravity = 9.8f * 1.5f;
    private const float MaxSpeed = 40f;

    /// <summary>The most cells one column carries (16 m).</summary>
    private const int MaxColumn = 64;

    /// <summary>How long a client keeps showing a fall that has stopped before the server's landing arrives.</summary>
    private const double ClientLinger = 2.0;

    /// <summary>How long sliding one cell over off an edge takes, in seconds.</summary>
    private const float SlideSeconds = 0.08f;

    private readonly GameContent _content;
    private readonly VoxelMesher _mesher;
    private readonly Dictionary<int, Fall> _falls = [];
    private readonly HashSet<BlockPos> _queued = [];
    private VoxelWorld? _world;
    private int _nextId = 1;

    public FallingSand(GameContent content)
    {
        _content = content;
        _mesher = new VoxelMesher(content);
    }

    /// <summary>
    /// Server: a fall started (a column taken out of the world, or a cell sliding off an edge from
    /// the side given by the last two numbers). Send it to clients.
    /// </summary>
    public event Action<int, BlockPos, int[], int, int>? Started;

    /// <summary>Server: one cell reached the ground. The handler puts it back (see <see cref="LooseSoil.Land"/>) and tells clients.</summary>
    public event Action<BlockPos, ushort>? Landed;

    /// <summary>Server: a fall is over (landed, slid on, or out of the world). Tell clients to stop drawing it.</summary>
    public event Action<int>? Ended;

    /// <summary>Server: takes a column out of the world for everyone. Returns false if it could not.</summary>
    public Func<List<BlockPos>, bool>? TakeOut { get; set; }

    public bool IsServer { get; set; }

    /// <summary>Server: the block bodies sand can land on (and join) as it falls.</summary>
    public BlockBodies? Bodies { get; set; }

    /// <summary>
    /// Server: a cell of sand comes off a block body at <paramref name="at"/> (see
    /// <see cref="BlockBodies.Spilled"/>) and falls from there, or from the nearest open cell.
    /// </summary>
    public void Drop(BlockPos at, ushort id)
    {
        if (_world is null)
            return;
        Launch(Open(at), [id], 0, 0);
    }

    /// <summary>
    /// The nearest cell to <paramref name="at"/>, beside or above it, that is neither solid ground
    /// nor inside a block body. Sand must start falling outside a body: a body's collider doesn't
    /// stop sand that starts inside it, so it would drop straight through and land under it.
    /// </summary>
    private BlockPos Open(BlockPos at)
    {
        bool Free(BlockPos p) => !_world!.IsSolid(p) && Bodies?.Occupies(p, p) != true;
        if (Free(at))
            return at;
        var seen = new HashSet<BlockPos> { at };
        var queue = new Queue<BlockPos>();
        queue.Enqueue(at);
        while (queue.Count > 0 && seen.Count < 128)
        {
            var p = queue.Dequeue();
            foreach (var next in (ReadOnlySpan<BlockPos>)[p.Offset(1, 0, 0), p.Offset(-1, 0, 0), p.Offset(0, 0, 1), p.Offset(0, 0, -1), p.Offset(0, 1, 0)])
            {
                if (!seen.Add(next) || !_world!.Topology.Contains(next))
                    continue;
                if (Free(next))
                    return next;
                queue.Enqueue(next);
            }
        }
        return at;
    }

    public void Attach(VoxelWorld world)
    {
        _world = world;
        if (IsServer)
            world.RegionChanged += (min, max) =>
            {
                // What may now fall (in it or on it) or slide off (beside it). Looked through a
                // slice per tick (see _PhysicsProcess): clearing a felled tree is a box of a
                // hundred thousand cells.
                _regions.Enqueue(VoxelWorld.Box(min.Offset(-1, 0, -1), max.Offset(1, 1, 1)).GetEnumerator());
            };
    }

    /// <summary>Edited boxes still to look through for falling material, a slice per tick.</summary>
    private readonly Queue<IEnumerator<BlockPos>> _regions = new();

    /// <summary>How many cells of edited boxes are looked at per tick.</summary>
    private const int ScanPerTick = 16384;

    public override void _PhysicsProcess(double delta)
    {
        if (_world is null)
            return;
        var falls = _content.FallsTable;
        for (var budget = ScanPerTick; budget > 0 && _regions.Count > 0;)
        {
            var cells = _regions.Peek();
            var more = true;
            while (budget-- > 0 && (more = cells.MoveNext()))
                if (falls[_world.GetBlock(cells.Current)])
                    _queued.Add(cells.Current);
            if (!more)
                _regions.Dequeue();
        }
        if (IsServer && _queued.Count > 0)
        {
            // Lowest first, so a column starts from its bottom cell.
            var positions = _queued.OrderBy(p => p.Y).ToList();
            _queued.Clear();
            foreach (var pos in positions)
            {
                if (LooseSoil.ShouldFall(_world, pos))
                    StartColumn(pos);
                else if (LooseSoil.Falls(_world, pos) && _world.IsSolid(pos.Offset(0, -1, 0)) && LooseSoil.Slide(_world, pos) is { } side)
                    StartSlide(pos, side);
            }
        }

        foreach (var fall in _falls.Values.ToList())
            Step(fall, (float)delta);
    }

    /// <summary>Server: the falling cell and every falling cell stacked on it go together.</summary>
    private void StartColumn(BlockPos bottom)
    {
        var cells = new List<ushort>();
        var positions = new List<BlockPos>();
        for (var at = bottom; positions.Count < MaxColumn && LooseSoil.Falls(_world!, at); at = at.Offset(0, 1, 0))
        {
            cells.Add(_world!.GetBlock(at));
            positions.Add(at);
        }
        if (cells.Count == 0 || TakeOut?.Invoke(positions) != true)
            return;
        Launch(bottom, cells, 0, 0);
    }

    /// <summary>Server: a cell at rest on the edge of a drop tips over into the side cell and falls on.</summary>
    private void StartSlide(BlockPos pos, BlockPos side)
    {
        var id = _world!.GetBlock(pos);
        if (TakeOut?.Invoke([pos]) != true)
            return;
        Launch(side, [id], side.X - pos.X, side.Z - pos.Z);
    }

    /// <summary>Server: starts a fall and tells clients.</summary>
    private void Launch(BlockPos bottom, List<ushort> cells, int fromX, int fromZ)
    {
        var id = _nextId++;
        Begin(id, bottom, cells, server: true, fromX, fromZ);
        Started?.Invoke(id, bottom, cells.Select(c => (int)c).ToArray(), fromX, fromZ);
    }

    /// <summary>Client: the server started a fall; draw it. (<paramref name="slideX"/>, <paramref name="slideZ"/>): the way it slid in, if it did.</summary>
    public void Show(int id, BlockPos bottom, int[] cells, int slideX, int slideZ)
    {
        if (cells.Length > 0)
            Begin(id, bottom, cells.Take(MaxColumn).Select(c => (ushort)c).ToList(), server: false, Math.Sign(slideX), Math.Sign(slideZ));
    }

    /// <summary>Client: the server landed a fall (its cells are back in the grid).</summary>
    public void Remove(int id)
    {
        if (_falls.Remove(id, out var fall))
            fall.Node.QueueFree();
    }

    private void Begin(int id, BlockPos bottom, List<ushort> cells, bool server, int slideX, int slideZ)
    {
        var fall = new Fall(id, bottom.X, bottom.Z, bottom.Y, cells, new Node3D(), server)
        {
            SlideFrom = new Vector2(slideX, slideZ),
            Slide = slideX != 0 || slideZ != 0 ? 1f : 0f,
        };
        fall.Node.Position = PositionOf(fall);
        fall.Node.AddChild(BuildModel(cells, bottom));
        AddChild(fall.Node);
        _falls[id] = fall;
    }

    /// <summary>Where a fall is drawn, in metres: on its way down, still easing over from the side it slid in from.</summary>
    private static Vector3 PositionOf(Fall fall)
    {
        // Ease out: quick off the edge, settling into the new column.
        var k = fall.Slide * fall.Slide;
        return new Vector3(fall.X - fall.SlideFrom.X * k, fall.Bottom, fall.Z - fall.SlideFrom.Y * k) * Cells.Size;
    }

    private void Step(Fall fall, float delta)
    {
        var world = _world!;
        // Where it will come to rest, looked up from the cell it was last fully inside (the ground may change meanwhile).
        var from = new BlockPos(fall.X, (int)MathF.Floor(fall.Bottom + 1e-3f), fall.Z);
        var rest = LooseSoil.Rest(world, from);
        fall.Speed = MathF.Min(fall.Speed + Gravity * delta, MaxSpeed);
        var was = fall.Bottom;
        fall.Bottom -= fall.Speed * delta / Cells.Size;
        fall.Slide = MathF.Max(0f, fall.Slide - delta / SlideSeconds);

        // A block body in the way, before the ground: the sand lands on it, or slides off its side.
        if (fall.Server && Bodies is not null)
        {
            var end = rest is { } g ? MathF.Max(fall.Bottom, g.Y) : fall.Bottom;
            var middle = new Vector2(fall.X + 0.5f, fall.Z + 0.5f) * Cells.Size;
            if (Bodies.CatchSand(new Vector3(middle.X, was * Cells.Size, middle.Y), new Vector3(middle.X, (end - 0.02f) * Cells.Size, middle.Y), fall.Cells, fall.Speed) is { } met)
            {
                var aside = new BlockPos(fall.X + met.Dx, (int)MathF.Floor(was), fall.Z + met.Dz);
                if (met.Caught || !world.IsSolid(aside))
                {
                    _falls.Remove(fall.Id);
                    fall.Node.QueueFree();
                    Ended?.Invoke(fall.Id);
                    if (met.Caught)
                        Sounds.PlayAt(this, new Vector3(middle.X, was * Cells.Size, middle.Y), Sounds.Steps.Sand, 0.5f, 0.95f, 2f);
                    else
                    {
                        var open = Open(aside);
                        Launch(open, fall.Cells, Math.Sign(open.X - fall.X), Math.Sign(open.Z - fall.Z));
                    }
                    return;
                }
            }
        }

        if (rest is { } r && fall.Bottom <= r.Y)
        {
            fall.Bottom = r.Y;
            fall.Node.Position = PositionOf(fall);
            if (fall.Server)
                Settle(fall, r);
            else if ((fall.Stopped += delta) > ClientLinger)
                Remove(fall.Id);
            return;
        }
        if (rest is null && fall.Bottom < world.Topology.Settings.MinY - 32)
        {
            // Fell out of the world.
            _falls.Remove(fall.Id);
            fall.Node.QueueFree();
            if (fall.Server)
                Ended?.Invoke(fall.Id);
            return;
        }
        fall.Node.Position = PositionOf(fall);
    }

    /// <summary>
    /// Server: a fall reached <paramref name="rest"/>. Its bottom cell lands there, or tips off
    /// an edge and falls on; the cells stacked on it fall on as a column of their own.
    /// </summary>
    private void Settle(Fall fall, BlockPos rest)
    {
        _falls.Remove(fall.Id);
        fall.Node.QueueFree();
        var bottom = fall.Cells[0];
        // Landed in under a body (it overhangs here): out from under it, or the body's ground
        // would be rebuilt with this cell inside it and throw it up.
        var under = Bodies?.Occupies(rest, rest) == true ? Open(rest) : rest;
        if (under != rest && !_world!.IsSolid(under.Offset(0, -1, 0)))
        {
            Ended?.Invoke(fall.Id);
            Launch(under, fall.Cells, Math.Sign(under.X - rest.X), Math.Sign(under.Z - rest.Z));
            return;
        }
        rest = under;
        if (LooseSoil.Slide(_world!, rest) is { } side)
        {
            Ended?.Invoke(fall.Id);
            Launch(side, [bottom], side.X - rest.X, side.Z - rest.Z);
        }
        else
        {
            Sounds.PlayAt(this, Cells.Center(rest), Sounds.Steps.Sand, 0.5f, 0.95f, 2f);
            Landed?.Invoke(rest, bottom);
            Ended?.Invoke(fall.Id);
        }
        if (fall.Cells.Count > 1)
            Launch(rest.Offset(0, 1, 0), fall.Cells.Skip(1).ToList(), 0, 0);
    }

    /// <summary>The column's look: the terrain mesher's crisp cells, textured like the ground where it started.</summary>
    private MeshInstance3D BuildModel(List<ushort> cells, BlockPos bottom)
    {
        // A one-cell border all round, so every face is drawn.
        var size = cells.Count + 2;
        var n = size + 2;
        var samples = new ushort[n * n * n];
        for (var i = 0; i < cells.Count; i++)
            samples[2 + (i + 2) * n + 2 * n * n] = cells[i];
        var mesh = _mesher.Mesh(samples, size, cellSize: Cells.Size);
        var material = BlockTextureAtlas.For(_content).CreateTerrainMaterial();
        var cutout = BlockTextureAtlas.For(_content).CreateTerrainMaterial(cutout: true);
        var corner = Cells.Corner(bottom.Offset(-1, -1, -1));
        foreach (var m in (ShaderMaterial[])[material, cutout])
        {
            m.SetShaderParameter("object_space", true);
            m.SetShaderParameter("grid_offset", corner);
        }
        return new MeshInstance3D
        {
            Mesh = mesh.IsEmpty ? null : ChunkStreamer.ToArrayMesh(mesh, material, cutout),
            Position = -Vector3.One * Cells.Size,
        };
    }

    private sealed class Fall(int id, int x, int z, float bottom, List<ushort> cells, Node3D node, bool server)
    {
        public int Id { get; } = id;
        public int X { get; } = x;
        public int Z { get; } = z;
        public float Bottom { get; set; } = bottom;
        public float Speed { get; set; }
        /// <summary>Easing over from the side it slid in from: 1 at the start, 0 once in its own column.</summary>
        public float Slide { get; set; }
        public Vector2 SlideFrom { get; init; }
        public double Stopped { get; set; }
        public List<ushort> Cells { get; } = cells;
        public Node3D Node { get; } = node;
        public bool Server { get; } = server;
    }
}
