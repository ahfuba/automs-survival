using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.Items;
using Automs.Core.World;
using Godot;

namespace Automs.Game.Net;

/// <summary>
/// Liquids: the server runs the <see cref="FluidSimulation"/> and sends the cells that changed
/// to clients in batches, one message per chunk. Clients only show them.
/// </summary>
public partial class NetSession
{
    /// <summary>Fluid steps a second.</summary>
    private const double FluidStep = 1.0 / 20;

    /// <summary>How often changed fluid cells are sent to clients.</summary>
    private const double FluidSendInterval = 0.1;

    /// <summary>The liquid simulation (servers only).</summary>
    public FluidSimulation? Fluids { get; private set; }

    private readonly HashSet<BlockPos> _fluidOutbox = [];

    /// <summary>
    /// What was last sent for each cell. A flowing river changes its cells by a few litres every
    /// step; a client only needs to hear when the change would show (a sixteenth of a cell), when
    /// a cell fills or empties, or when the fluid changes.
    /// </summary>
    private readonly Dictionary<BlockPos, ushort> _fluidSent = [];

    private const int FluidSendStep = Fluid.Full / 16;
    private double _fluidClock;
    private double _sinceFluidSend;

    private void StartFluids()
    {
        Fluids = new FluidSimulation(World!)
        {
            // Lava setting into rock is a block change like any other: for everyone, with sound.
            SetBlock = (pos, id) => SetCellsEverywhere([pos], id, worked: false),
        };
        World!.FluidsChanged += changed =>
        {
            if (Mode is Role.Host or Role.DedicatedServer)
                _fluidOutbox.UnionWith(changed);
        };
    }

    private void StepFluids(double delta)
    {
        if (Fluids is null)
            return;
        _fluidClock = Math.Min(_fluidClock + delta, FluidStep * 3); // never more than 3 steps to catch up
        while (_fluidClock >= FluidStep)
        {
            _fluidClock -= FluidStep;
            Fluids.Step();
        }
        _sinceFluidSend += delta;
        if (_sinceFluidSend < FluidSendInterval || _fluidOutbox.Count == 0)
            return;
        _sinceFluidSend = 0;
        // Only to players who have joined: anyone still joining gets these chunks whole.
        var peers = _players.Keys.Where(id => id != LocalId).ToArray();
        if (_fluidSent.Count > 500_000)
            _fluidSent.Clear(); // only a filter: at worst a few cells are sent again
        if (peers.Length > 0)
            foreach (var group in _fluidOutbox.GroupBy(p => World!.Topology.ChunkOf(p)))
            {
                var cells = group.Where(Shows).ToArray();
                if (cells.Length == 0)
                    continue;
                var size = World!.Topology.Settings.ChunkSize;
                var index = new int[cells.Length];
                var values = new int[cells.Length];
                for (var i = 0; i < cells.Length; i++)
                {
                    var (x, y, z) = World!.Topology.LocalInChunk(cells[i]);
                    index[i] = x + size * (y + size * z);
                    values[i] = World.PeekFluid(cells[i]).Packed;
                }
                foreach (var peer in peers)
                    RpcId(peer, MethodName.FluidCells, group.Key.X, group.Key.Y, group.Key.Z, index, values);
            }
        _fluidOutbox.Clear();
    }

    /// <summary>Whether a changed cell is worth sending (and if so, remembers it as sent).</summary>
    private bool Shows(BlockPos cell)
    {
        var now = World!.PeekFluid(cell);
        if (_fluidSent.TryGetValue(cell, out var packed))
        {
            var was = new Fluid(packed);
            if (was.Type == now.Type && was.IsEmpty == now.IsEmpty && (was.Amount == Fluid.Full) == (now.Amount == Fluid.Full)
                && Math.Abs(was.Amount - now.Amount) < FluidSendStep)
                return false;
        }
        _fluidSent[cell] = now.Packed;
        return true;
    }

    /// <summary>Client: fluid in cells of one chunk changed on the server.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void FluidCells(int cx, int cy, int cz, int[] index, int[] values)
    {
        if (World is null || index.Length != values.Length)
            return;
        var size = World.Topology.Settings.ChunkSize;
        var changed = new List<BlockPos>(index.Length);
        for (var i = 0; i < index.Length; i++)
        {
            var k = index[i];
            if ((uint)k >= size * size * size)
                continue;
            var (x, y, z) = (k % size, k / size % size, k / (size * size));
            var fluid = new Fluid((ushort)values[i]);
            if (!fluid.IsEmpty && fluid.Type > _content.Fluids.Count)
                continue;
            var pos = new BlockPos(cx * size + x, cy * size + y, cz * size + z);
            if (World.WriteFluid(pos, fluid))
                changed.Add(pos);
        }
        World.RaiseFluids(changed);
    }

    // ── Buckets ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Uses the bucket in a hotbar slot on a cell: an empty one scoops up a cubic metre of the
    /// fluid there, a full one pours its fluid into the cell.
    /// </summary>
    public void UseBucket(BlockPos cell, int slot)
    {
        if (IsAuthority)
            HandleBucket(LocalId, cell, slot);
        else
            RpcId(1, MethodName.SubmitBucket, ToVector(cell), slot);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SubmitBucket(Vector3I cell, int slot)
    {
        if (IsAuthority)
            HandleBucket(Multiplayer.GetRemoteSenderId(), new BlockPos(cell.X, cell.Y, cell.Z), slot);
    }

    private void HandleBucket(long sender, BlockPos cell, int slot)
    {
        if (World is null || Fluids is null || !_players.TryGetValue(sender, out var player) ||
            (uint)slot >= Inventory.HotbarSize || !CanReach(player, cell))
            return;
        var stack = player.Inventory[slot];
        if (stack.IsEmpty || _content.Item(stack.Item).Bucket is not { } bucket)
        {
            SendInventory(sender);
            return;
        }

        int result;
        if (bucket.Fluid is null)
        {
            // Scoop up a cubic metre (a nearly full one counts; a puddle is left alone).
            var there = World.PeekFluid(cell);
            if (there.IsEmpty || there.Amount < Fluid.Full / 2 && !player.Creative)
                return;
            var (type, taken) = Fluids.Take(cell, Fluid.Full);
            if (taken == 0)
                return;
            var full = _content.Items.FirstOrDefault(e => e.Value.Bucket?.Fluid is { } f && _content.FluidId(f) == type);
            if (full is null)
            {
                Fluids.Pour(cell, type, taken); // no bucket for it: put it back
                return;
            }
            result = full.RuntimeId;
        }
        else
        {
            var type = _content.FluidId(bucket.Fluid.Value);
            if (World.IsSolid(cell) || Fluids.Pour(cell, type, Fluid.Full) == 0)
                return;
            result = _content.ItemId(BaseItems.BucketId);
        }
        if (player.Creative)
            return; // creative buckets never empty or fill
        player.Inventory.Take(slot, 1);
        var into = new ItemStack(result, 1);
        if (player.Inventory[slot].IsEmpty)
            player.Inventory.Set(slot, into);
        else if (!player.Inventory.Insert(into, _content).IsEmpty)
            Items.DropFromBox(cell, cell, into);
        SendInventory(sender);
    }
}
