using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Game.World;
using Godot;

namespace Automs.Game.Items;

/// <summary>
/// An item lying in the world, simulated on the server: a small rigid body that tumbles, rolls
/// and settles. Items collide with terrain, each other and block bodies, but not with players.
/// </summary>
public partial class ItemEntity : RigidBody3D
{
    public const uint TerrainLayer = PhysicsLayers.Terrain;
    public const uint ItemLayer = PhysicsLayers.Items;

    private static readonly PhysicsMaterial Surface = new() { Friction = 0.9f, Bounce = 0.12f };

    private readonly GameContent _content;
    private readonly bool _draw;

    public ItemEntity(GameContent content, int netId, ItemStack stack, bool draw)
    {
        _content = content;
        _draw = draw;
        NetId = netId;
        Stack = stack;
    }

    public ItemEntity() : this(null!, 0, default, false) { }

    public int NetId { get; }
    public ItemStack Stack { get; private set; }
    public Node3D? Model { get; private set; }

    /// <summary>Seconds since it appeared.</summary>
    public double Age { get; set; }

    /// <summary>Nobody can pick it up until this runs out (so thrown items fly first).</summary>
    public double PickupDelay { get; set; }

    /// <summary>Whether its resting pose has been sent to clients.</summary>
    public bool SentResting { get; set; }

    public bool Resting => Sleeping || Freeze;

    public override void _Ready()
    {
        Mass = 0.25f;
        PhysicsMaterialOverride = Surface;
        ContinuousCd = true;
        LinearDamp = 0.05f;
        AngularDamp = 0.8f;
        CollisionLayer = ItemLayer;
        CollisionMask = PhysicsLayers.ItemMask;
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = ItemModel.Size(_content, Stack.Item) } });
        if (_draw)
        {
            Model = ItemModel.Build(_content, Stack);
            AddChild(Model);
        }
    }

    public void SetStack(ItemStack stack)
    {
        var redraw = ItemModel.Pieces(stack.Count) != ItemModel.Pieces(Stack.Count);
        Stack = stack;
        if (redraw && Model is not null)
            ItemModel.Fill(Model, _content, stack);
    }
}
