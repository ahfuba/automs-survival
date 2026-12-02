namespace Automs.Core.World.Generation;

/// <summary>Seeded 2D Perlin noise with fractal (fBm) layering. Thread-safe after construction.</summary>
public sealed class PerlinNoise
{
    private readonly byte[] _perm = new byte[512];

    public PerlinNoise(ulong seed)
    {
        var p = new byte[256];
        for (var i = 0; i < 256; i++)
            p[i] = (byte)i;

        var state = seed;
        for (var i = 255; i > 0; i--)
        {
            var j = (int)(Hashing.SplitMix64(ref state) % (ulong)(i + 1));
            (p[i], p[j]) = (p[j], p[i]);
        }
        for (var i = 0; i < 512; i++)
            _perm[i] = p[i & 255];
    }

    /// <summary>Noise in roughly [-1, 1].</summary>
    public double Noise2(double x, double y)
    {
        var xi = (int)Math.Floor(x);
        var yi = (int)Math.Floor(y);
        double xf = x - xi, yf = y - yi;
        int X = xi & 255, Y = yi & 255;
        double u = Fade(xf), v = Fade(yf);

        int aa = _perm[_perm[X] + Y], ab = _perm[_perm[X] + Y + 1];
        int ba = _perm[_perm[X + 1] + Y], bb = _perm[_perm[X + 1] + Y + 1];

        return Lerp(v,
            Lerp(u, Grad(aa, xf, yf), Grad(ba, xf - 1, yf)),
            Lerp(u, Grad(ab, xf, yf - 1), Grad(bb, xf - 1, yf - 1)));
    }

    /// <summary>Fractal noise: several octaves of <see cref="Noise2"/>, normalized to roughly [-1, 1].</summary>
    public double Fbm2(double x, double y, int octaves, double lacunarity = 2.0, double gain = 0.5)
    {
        double sum = 0, amplitude = 1, norm = 0;
        for (var i = 0; i < octaves; i++)
        {
            sum += amplitude * Noise2(x, y);
            norm += amplitude;
            x *= lacunarity;
            y *= lacunarity;
            amplitude *= gain;
        }
        return sum / norm;
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);

    private static double Lerp(double t, double a, double b) => a + t * (b - a);

    private static double Grad(int hash, double x, double y) => (hash & 7) switch
    {
        0 => x + y,
        1 => -x + y,
        2 => x - y,
        3 => -x - y,
        4 => x,
        5 => -x,
        6 => y,
        _ => -y,
    };
}

/// <summary>Deterministic hashing for world generation. Same inputs, same result, on every machine.</summary>
public static class Hashing
{
    public static ulong SplitMix64(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>A value in [0, 1) for a block position and a salt.</summary>
    public static double Random01(ulong seed, int x, int y, int z, ulong salt)
    {
        var state = seed ^ salt;
        state ^= (ulong)(uint)x * 0x9E3779B1UL;
        state ^= (ulong)(uint)y * 0x85EBCA77UL << 21;
        state ^= (ulong)(uint)z * 0xC2B2AE3DUL << 42;
        return (SplitMix64(ref state) >> 11) * (1.0 / (1UL << 53));
    }

    /// <summary>Derives an independent seed for one generator feature.</summary>
    public static ulong Derive(long worldSeed, ulong salt)
    {
        var state = (ulong)worldSeed ^ salt;
        return SplitMix64(ref state);
    }
}
