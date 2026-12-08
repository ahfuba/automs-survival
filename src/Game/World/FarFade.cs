using Godot;

namespace Automs.Game.World;

/// <summary>
/// The hand-over from the near world (chunks of blocks) to the long view (<see cref="FarTerrain"/>),
/// as global shader values (see <c>FarFade.gdshaderinc</c>): where the viewer is, and the bands
/// over which blocks dissolve into the far terrain and far trees into the forest canopy. Until
/// the long view sets them, nothing fades.
/// </summary>
public static class FarFade
{
    /// <summary>Bands far past anything: no fading.</summary>
    public static readonly Vector4 Off = new(1e9f, 2e9f, 1e9f, 2e9f);

    private static bool _registered;

    /// <summary>Declares the values; before any shader that reads them is made.</summary>
    public static void Register()
    {
        if (_registered)
            return;
        _registered = true;
        RenderingServer.GlobalShaderParameterAdd("far_viewer", RenderingServer.GlobalShaderParameterType.Vec3, Vector3.Zero);
        RenderingServer.GlobalShaderParameterAdd("far_band", RenderingServer.GlobalShaderParameterType.Vec4, Off);
    }

    public static void SetViewer(Vector3 at) => RenderingServer.GlobalShaderParameterSet("far_viewer", at);

    /// <summary>Blocks give way to far terrain from <paramref name="blocksFrom"/> to <paramref name="blocksTo"/> metres; far trees to canopy over the second pair.</summary>
    public static void SetBands(float blocksFrom, float blocksTo, float treesFrom, float treesTo) =>
        RenderingServer.GlobalShaderParameterSet("far_band", new Vector4(blocksFrom, blocksTo, treesFrom, treesTo));

    public static void Reset() => RenderingServer.GlobalShaderParameterSet("far_band", Off);
}
