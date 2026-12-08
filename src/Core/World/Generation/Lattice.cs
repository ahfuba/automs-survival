namespace Automs.Core.World.Generation;

/// <summary>
/// 3D noise sampled every <see cref="Step"/> cells and blended in between, so caves and cliffs
/// cost a few noise samples per chunk instead of one per cell. A single cell and a whole chunk
/// (<see cref="Fill"/>) blend the very same corner values, so they always agree.
/// </summary>
internal sealed class Lattice(Func<int, int, int, double> sample)
{
    /// <summary>Cells between samples.</summary>
    public const int Step = 4;

    private double Corner(int i, int j, int k) => sample(i * Step, j * Step, k * Step);

    /// <summary>The blended value at one cell.</summary>
    public double At(int x, int y, int z)
    {
        int i = x >> 2, j = y >> 2, k = z >> 2; // floor division by 4, negatives too
        return Blend(
            Corner(i, j, k), Corner(i + 1, j, k), Corner(i, j + 1, k), Corner(i + 1, j + 1, k),
            Corner(i, j, k + 1), Corner(i + 1, j, k + 1), Corner(i, j + 1, k + 1), Corner(i + 1, j + 1, k + 1),
            (x & 3) * 0.25, (y & 3) * 0.25, (z & 3) * 0.25);
    }

    /// <summary>The corner values covering a box of cells (inclusive), to read many cells from.</summary>
    public Patch Fill(int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
    {
        int i0 = minX >> 2, j0 = minY >> 2, k0 = minZ >> 2;
        int ni = (maxX >> 2) - i0 + 2, nj = (maxY >> 2) - j0 + 2, nk = (maxZ >> 2) - k0 + 2;
        var values = new double[ni * nj * nk];
        for (var k = 0; k < nk; k++)
        for (var j = 0; j < nj; j++)
        for (var i = 0; i < ni; i++)
            values[i + ni * (j + nj * k)] = Corner(i0 + i, j0 + j, k0 + k);
        return new Patch(this, i0, j0, k0, ni, nj, nk, values);
    }

    internal static double Blend(
        double c000, double c100, double c010, double c110,
        double c001, double c101, double c011, double c111,
        double fx, double fy, double fz)
    {
        var x00 = c000 + (c100 - c000) * fx;
        var x10 = c010 + (c110 - c010) * fx;
        var x01 = c001 + (c101 - c001) * fx;
        var x11 = c011 + (c111 - c011) * fx;
        var y0 = x00 + (x10 - x00) * fy;
        var y1 = x01 + (x11 - x01) * fy;
        return y0 + (y1 - y0) * fz;
    }

    /// <summary>A lattice's corners over a box, read without sampling again.</summary>
    internal sealed class Patch(Lattice lattice, int i0, int j0, int k0, int ni, int nj, int nk, double[] values)
    {
        public double At(int x, int y, int z)
        {
            int i = (x >> 2) - i0, j = (y >> 2) - j0, k = (z >> 2) - k0;
            if (i < 0 || j < 0 || k < 0 || i + 1 >= ni || j + 1 >= nj || k + 1 >= nk)
                return lattice.At(x, y, z); // outside the box: sample (same result, slower)
            var a = i + ni * (j + nj * k);
            int dj = ni, dk = ni * nj;
            return Blend(
                values[a], values[a + 1], values[a + dj], values[a + dj + 1],
                values[a + dk], values[a + dk + 1], values[a + dk + dj], values[a + dk + dj + 1],
                (x & 3) * 0.25, (y & 3) * 0.25, (z & 3) * 0.25);
        }
    }
}
