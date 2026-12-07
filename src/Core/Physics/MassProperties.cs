using System.Numerics;

namespace Automs.Core.Physics;

/// <summary>
/// How a rigid group of cells carries its weight: its mass, centre of mass, and inertia tensor
/// (how hard it is to set turning about each axis), worked out from every cell's own mass and
/// where it sits. A stone end makes a beam turn sluggishly about that end; an L shape turns about
/// tilted axes.
/// </summary>
/// <remarks>
/// <para>Physics engines take inertia as three numbers along the body's own axes (its principal
/// moments), so <see cref="Principal"/> also gives the turn from the cells' axes to those axes.
/// The body is then set up turned that way, with its cells turned back inside it.</para>
/// <para>Each cell is a cube of side <c>size</c> about its own centre (or something lighter, see
/// <see cref="Add"/>), plus its mass times its distance squared from the whole's centre (the
/// parallel-axis rule).</para>
/// </remarks>
public sealed class MassProperties
{
    private double _mass;
    private double _sx, _sy, _sz;            // first moments: Σ m·r
    private double _xx, _yy, _zz, _xy, _xz, _yz; // second moments about the origin: Σ m·r·rᵀ
    private double _own;                     // Σ each cell's inertia about its own centre (taken as the same about every axis)

    /// <summary>
    /// Adds a cell: its centre, its mass, and its inertia about its own centre (the same about
    /// every axis: a cube's is m·s²/6).
    /// </summary>
    public void Add(Vector3 center, float mass, float own)
    {
        if (mass <= 0)
            return;
        double m = mass, x = center.X, y = center.Y, z = center.Z;
        _mass += m;
        _sx += m * x;
        _sy += m * y;
        _sz += m * z;
        _xx += m * x * x;
        _yy += m * y * y;
        _zz += m * z * z;
        _xy += m * x * y;
        _xz += m * x * z;
        _yz += m * y * z;
        _own += own;
    }

    /// <summary>A cube of side <paramref name="size"/> about its own centre: m·s²/6.</summary>
    public static float CubeInertia(float mass, float size) => mass * size * size / 6f;

    public float Mass => (float)_mass;

    public Vector3 Center => _mass > 0 ? new Vector3((float)(_sx / _mass), (float)(_sy / _mass), (float)(_sz / _mass)) : Vector3.Zero;

    /// <summary>The inertia tensor about the centre of mass, in the cells' axes.</summary>
    public Tensor Inertia
    {
        get
        {
            if (_mass <= 0)
                return default;
            double cx = _sx / _mass, cy = _sy / _mass, cz = _sz / _mass;
            // Second moments about the centre: Σ m r rᵀ − M c cᵀ.
            var xx = _xx - _mass * cx * cx;
            var yy = _yy - _mass * cy * cy;
            var zz = _zz - _mass * cz * cz;
            var xy = _xy - _mass * cx * cy;
            var xz = _xz - _mass * cx * cz;
            var yz = _yz - _mass * cy * cz;
            return new Tensor(
                (float)(_own + yy + zz), (float)(_own + xx + zz), (float)(_own + xx + yy),
                (float)-xy, (float)-xz, (float)-yz);
        }
    }

    /// <summary>
    /// The principal moments of <see cref="Inertia"/> and the turn that takes the body's axes to
    /// the cells' axes: a vector along the body's X is <c>Vector3.Transform(UnitX, Axes)</c> in the cells.
    /// </summary>
    public (Vector3 Moments, Quaternion Axes) Principal() => Inertia.Principal();

    /// <summary>A symmetric 3 × 3 inertia tensor: its diagonal and its products (the off-diagonal entries).</summary>
    public readonly record struct Tensor(float XX, float YY, float ZZ, float XY, float XZ, float YZ)
    {
        public float this[int r, int c] => (r, c) switch
        {
            (0, 0) => XX, (1, 1) => YY, (2, 2) => ZZ,
            (0, 1) or (1, 0) => XY,
            (0, 2) or (2, 0) => XZ,
            _ => YZ,
        };

        /// <summary>This tensor applied to a vector (angular momentum of a spin, in these axes).</summary>
        public Vector3 Times(Vector3 v) => new(
            XX * v.X + XY * v.Y + XZ * v.Z,
            XY * v.X + YY * v.Y + YZ * v.Z,
            XZ * v.X + YZ * v.Y + ZZ * v.Z);

        /// <summary>
        /// Its eigenvalues (the principal moments) and the turn whose columns are the matching
        /// eigenvectors, right-handed. Cyclic Jacobi: exact enough in a handful of sweeps.
        /// </summary>
        public (Vector3 Moments, Quaternion Axes) Principal()
        {
            var a = new double[3, 3];
            for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
                a[r, c] = this[r, c];
            var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            for (var sweep = 0; sweep < 32; sweep++)
            {
                var off = Math.Abs(a[0, 1]) + Math.Abs(a[0, 2]) + Math.Abs(a[1, 2]);
                var scale = Math.Abs(a[0, 0]) + Math.Abs(a[1, 1]) + Math.Abs(a[2, 2]);
                if (off <= 1e-12 * Math.Max(scale, 1e-30))
                    break;
                for (var p = 0; p < 2; p++)
                for (var q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-30)
                        continue;
                    // Rotate in the p–q plane to zero a[p, q].
                    var theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    var t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    if (theta == 0)
                        t = 1;
                    var cos = 1 / Math.Sqrt(t * t + 1);
                    var sin = t * cos;
                    for (var k = 0; k < 3; k++)
                    {
                        var akp = a[k, p];
                        var akq = a[k, q];
                        a[k, p] = cos * akp - sin * akq;
                        a[k, q] = sin * akp + cos * akq;
                    }
                    for (var k = 0; k < 3; k++)
                    {
                        var apk = a[p, k];
                        var aqk = a[q, k];
                        a[p, k] = cos * apk - sin * aqk;
                        a[q, k] = sin * apk + cos * aqk;
                    }
                    for (var k = 0; k < 3; k++)
                    {
                        var vkp = v[k, p];
                        var vkq = v[k, q];
                        v[k, p] = cos * vkp - sin * vkq;
                        v[k, q] = sin * vkp + cos * vkq;
                    }
                }
            }
            var x = new Vector3((float)v[0, 0], (float)v[1, 0], (float)v[2, 0]);
            var y = new Vector3((float)v[0, 1], (float)v[1, 1], (float)v[2, 1]);
            var z = Vector3.Cross(x, y); // right-handed, whatever sign Jacobi left the third column
            var matrix = new Matrix4x4(
                x.X, x.Y, x.Z, 0,
                y.X, y.Y, y.Z, 0,
                z.X, z.Y, z.Z, 0,
                0, 0, 0, 1);
            var turn = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
            return (new Vector3((float)a[0, 0], (float)a[1, 1], (float)a[2, 2]), turn);
        }
    }
}
