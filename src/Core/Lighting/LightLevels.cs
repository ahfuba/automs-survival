namespace Automs.Core.Lighting;

/// <summary>
/// Four light channels, 0–15 each, in one ushort: sky (how much of the open sky reaches a cell;
/// its colour comes from the time of day) and red, green, blue light from glowing blocks.
/// </summary>
public static class LightLevels
{
    public const int Max = 15;

    public static ushort Pack(int sky, int r, int g, int b) => (ushort)((sky << 12) | (r << 8) | (g << 4) | b);

    public static int Sky(ushort light) => light >> 12;
    public static int Red(ushort light) => (light >> 8) & 15;
    public static int Green(ushort light) => (light >> 4) & 15;
    public static int Blue(ushort light) => light & 15;

    /// <summary>Each channel the larger of the two.</summary>
    public static ushort Max4(ushort a, ushort b) => Pack(
        Math.Max(Sky(a), Sky(b)), Math.Max(Red(a), Red(b)), Math.Max(Green(a), Green(b)), Math.Max(Blue(a), Blue(b)));
}
