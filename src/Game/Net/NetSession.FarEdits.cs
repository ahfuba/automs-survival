using Automs.Core.Saving;
using Automs.Core.World;
using Godot;

namespace Automs.Game.Net;

/// <summary>
/// Changes to the world as the long view shows them: the server sums up each chunk column players
/// have changed (<see cref="FarColumn"/>: the ground as it is, and the builds and trees on it) a
/// moment after the changes there settle, and sends it to everyone; joining players get them all.
/// The long view (<see cref="World.FarTerrain"/>) draws those columns from them instead of the seed.
/// </summary>
public partial class NetSession
{
    /// <summary>The changed columns known here (every machine: the server's own, and what clients were sent).</summary>
    public FarEdits FarEdits { get; } = new();

    /// <summary>A column is summed up once nothing has changed in it for this long (seconds), so a build in progress isn't redone every block.</summary>
    private const double FarSettle = 1.0;

    /// <summary>Columns summed up per frame at most (each takes a few milliseconds).</summary>
    private const int FarPerFrame = 2;

    /// <summary>Server: columns changed since last summed up: the heights changed, and when last.</summary>
    private readonly Dictionary<(int X, int Z), (int Low, int High, double At)> _farDirty = [];

    /// <summary>Server: columns of the save still to sum up after loading (heights of their saved chunks).</summary>
    private readonly Queue<((int X, int Z) Column, int Low, int High)> _farBacklog = [];

    private void StartFarEdits()
    {
        FarEdits.Clear();
        World!.RegionChanged += OnRegionChangedForFar;
        // Everything already changed in the save, summed up a few columns a frame.
        if (World.Store is RegionStore store)
        {
            var size = World.ChunkSize;
            foreach (var group in store.AllSavedChunks().GroupBy(c => (c.X, c.Z)))
                _farBacklog.Enqueue((group.Key, group.Min(c => c.Y) * size, group.Max(c => c.Y) * size + size - 1));
            if (_farBacklog.Count > 0)
                GD.Print($"Far view: summing up {_farBacklog.Count} changed chunk columns from the save");
        }
    }

    private void OnRegionChangedForFar(BlockPos min, BlockPos max)
    {
        if (Mode is not (Role.Offline or Role.Host or Role.DedicatedServer))
            return;
        var size = World!.ChunkSize;
        for (var cz = FarColumn.FloorDiv(min.Z, size); cz <= FarColumn.FloorDiv(max.Z, size); cz++)
        for (var cx = FarColumn.FloorDiv(min.X, size); cx <= FarColumn.FloorDiv(max.X, size); cx++)
        {
            var (low, high) = _farDirty.TryGetValue((cx, cz), out var d) ? (Math.Min(d.Low, min.Y), Math.Max(d.High, max.Y)) : (min.Y, max.Y);
            _farDirty[(cx, cz)] = (low, high, Now);
        }
    }

    /// <summary>Server, every frame: sums up columns whose changes have settled (and the save's), and sends what's new.</summary>
    private void StepFarEdits()
    {
        if (World is null || (_farDirty.Count == 0 && _farBacklog.Count == 0))
            return;
        var done = 0;
        if (_farDirty.Count > 0)
            foreach (var (column, (low, high, at)) in _farDirty.ToList())
            {
                if (done >= FarPerFrame)
                    return;
                if (Now - at < FarSettle)
                    continue;
                _farDirty.Remove(column);
                SumUp(column, low, high);
                done++;
            }
        while (done < FarPerFrame && _farBacklog.TryDequeue(out var next))
        {
            SumUp(next.Column, next.Low, next.High);
            done++;
        }
    }

    private void SumUp((int X, int Z) column, int low, int high)
    {
        if (FarEdits.Get(column.X, column.Z) is { } old)
            (low, high) = (Math.Min(low, old.Low), Math.Max(high, old.High));
        FarColumn summary;
        try
        {
            summary = FarColumn.Summarize(World!, column.X, column.Z, low, high);
        }
        catch (Exception e)
        {
            GD.PushError($"Summing up chunk column {column} for the far view failed: {e.Message}");
            return;
        }
        if (FarEdits.Get(column.X, column.Z) is { } previous && previous.SameAs(summary))
            return;
        FarEdits.Set(summary);
        if (Mode is Role.Host or Role.DedicatedServer)
            Rpc(MethodName.FarColumnChanged, summary.Encode());
    }

    /// <summary>Tells a joining player every changed column.</summary>
    private void SendFarEditsTo(long peer)
    {
        foreach (var column in FarEdits.All)
            RpcId(peer, MethodName.FarColumnChanged, column.Encode());
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void FarColumnChanged(byte[] data)
    {
        try
        {
            FarEdits.Set(FarColumn.Decode(data));
        }
        catch (Exception e)
        {
            GD.PushError($"A far view column from the server couldn't be read: {e.Message}");
        }
    }
}
