using Automs.Core.Fluids;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Block bodies in liquids: each block that is under is lifted by the liquid it pushes aside
/// (its material's <see cref="Core.Physics.PhysicsMaterial.Buoyancy"/> times the liquid's
/// density) and slowed by drag where it is, so a log floats and rolls level, a raft of planks
/// carries a little, and stone sinks, slowly.
/// </summary>
public partial class BlockBodies
{
    /// <summary>How hard a liquid holds back a block moving through it (per unit of the liquid's drag), N per m/s.</summary>
    private const float FluidDragPerBlock = 220f;

    private void Float(Body body)
    {
        if (_world is null)
            return;
        var rigid = body.Rigid;
        var g = 9.8f * GravityScale;
        var node = body.CellsNode.GlobalTransform;
        var origin = rigid.GlobalPosition;
        foreach (var block in body.Blocks)
        {
            var center = node * Center(block.Local);
            var cell = Cells.At(center);
            var fluid = _world.PeekFluid(cell);
            if (fluid.IsEmpty)
            {
                // The block's lower half may still be in the cell below.
                cell = cell with { Y = cell.Y - 1 };
                fluid = _world.PeekFluid(cell);
                if (fluid.IsEmpty)
                    continue;
            }
            var covered = !_world.PeekFluid(cell with { Y = cell.Y + 1 }).IsEmpty;
            var surface = cell.Y + (covered ? 1f : FluidMesher.Height(fluid));
            var under = Mathf.Clamp(surface - (center.Y - 0.5f), 0f, 1f);
            if (under <= 0)
                continue;
            var kind = _content.FluidType(fluid.Type);
            var material = _content.Block(block.Id).Material;
            var offset = center - origin;
            var lift = material.Buoyancy * kind.Density * material.Density * g * under;
            var velocity = rigid.LinearVelocity + rigid.AngularVelocity.Cross(offset);
            var drag = -velocity * FluidDragPerBlock * kind.Drag * under;
            rigid.ApplyForce(new Vector3(0, lift, 0) + drag, offset);
        }
    }

    /// <summary>Liquid reaching a body at rest wakes it, so it can float off.</summary>
    private void OnFluidsChanged(IReadOnlyCollection<BlockPos> changed)
    {
        if (!IsServer || _bodies.Count == 0 || changed.Count == 0)
            return;
        foreach (var body in _bodies.Values)
        {
            if (!body.Rigid.Sleeping)
                continue;
            var at = body.Rigid.GlobalTransform * body.Rigid.CenterOfMass;
            var reach = body.Radius + 1.5f;
            foreach (var cell in changed)
                if (Cells.Center(cell).DistanceSquaredTo(at) <= reach * reach)
                {
                    body.Rigid.Sleeping = false;
                    break;
                }
        }
    }
}
