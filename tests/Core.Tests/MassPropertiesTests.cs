using System.Numerics;
using Automs.Core.Physics;

namespace Automs.Core.Tests;

public sealed class MassPropertiesTests
{
    private static MassProperties Of(params (Vector3 At, float Mass)[] cells)
    {
        var props = new MassProperties();
        foreach (var (at, mass) in cells)
            props.Add(at, mass, MassProperties.CubeInertia(mass, 1));
        return props;
    }

    [Fact]
    public void One_cube_is_a_cube()
    {
        var props = Of((new Vector3(3.5f, 1.5f, -2.5f), 60));
        Assert.Equal(60, props.Mass);
        Assert.Equal(new Vector3(3.5f, 1.5f, -2.5f), props.Center);
        var i = props.Inertia;
        Assert.Equal(10, i.XX, 3);
        Assert.Equal(10, i.YY, 3);
        Assert.Equal(10, i.ZZ, 3);
        Assert.Equal(0, i.XY, 3);
    }

    [Fact]
    public void A_heavy_end_pulls_the_centre_over_and_the_inertia_matches_the_parallel_axis_rule()
    {
        // Two cubes a metre apart along X: 150 kg at x 0.5, 50 kg at x 1.5.
        var props = Of((new Vector3(0.5f, 0.5f, 0.5f), 150), (new Vector3(1.5f, 0.5f, 0.5f), 50));
        Assert.Equal(0.75f, props.Center.X, 4);
        var i = props.Inertia;
        // About X: just the cubes' own. About Y and Z: own plus m·d² (d = 0.25 and 0.75).
        Assert.Equal(200 / 6f, i.XX, 2);
        Assert.Equal(200 / 6f + 150 * 0.0625f + 50 * 0.5625f, i.YY, 2);
        Assert.Equal(i.YY, i.ZZ, 3);
    }

    [Fact]
    public void An_L_has_products_and_its_principal_axes_diagonalise_it()
    {
        var props = Of(
            (new Vector3(0.5f, 0.5f, 0.5f), 40), (new Vector3(0.5f, 1.5f, 0.5f), 40), (new Vector3(0.5f, 2.5f, 0.5f), 40),
            (new Vector3(1.5f, 0.5f, 0.5f), 150), (new Vector3(2.5f, 0.5f, 0.5f), 150));
        var i = props.Inertia;
        Assert.True(Math.Abs(i.XY) > 1, $"XY {i.XY}");

        var (moments, axes) = props.Principal();
        // Each body axis, turned into the cells' axes, is an eigenvector: I·a = λ·a.
        var units = new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };
        for (var k = 0; k < 3; k++)
        {
            var a = Vector3.Transform(units[k], axes);
            var lambda = k == 0 ? moments.X : k == 1 ? moments.Y : moments.Z;
            var error = (i.Times(a) - lambda * a).Length();
            Assert.True(error < 1e-2f * lambda, $"axis {k}: |I·a − λa| = {error}");
        }
        // The moments add up to the same trace.
        Assert.Equal(i.XX + i.YY + i.ZZ, moments.X + moments.Y + moments.Z, 1);
    }

    [Fact]
    public void Already_diagonal_needs_no_turn()
    {
        var props = Of((new Vector3(0.5f, 0.5f, 0.5f), 10), (new Vector3(4.5f, 0.5f, 0.5f), 10));
        var (_, axes) = props.Principal();
        Assert.True(Math.Abs(Math.Abs(axes.W) - 1) < 1e-5f || Vector3.Transform(Vector3.UnitX, axes).X is > 0.9999f or < -0.9999f);
    }
}
