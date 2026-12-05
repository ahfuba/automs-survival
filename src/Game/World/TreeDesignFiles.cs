using Automs.Core.Content;
using Automs.Core.World.Generation;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The tree designs players have built and saved, kept as JSON files in <c>assets/trees</c> (part of
/// the game, so they ship with it and go into version control). Loaded at startup; F7 in game saves
/// a new one.
/// </summary>
public static class TreeDesignFiles
{
    public const string Folder = "res://assets/trees/";

    /// <summary>
    /// Every design in the folder, sorted by name (the order matters: it's part of which design a
    /// tree gets). Broken files and unknown blocks are skipped with a warning.
    /// </summary>
    public static List<TreeDesign> Load(GameContent content)
    {
        var designs = new List<TreeDesign>();
        if (!DirAccess.DirExistsAbsolute(Folder))
            return designs;
        foreach (var file in DirAccess.GetFilesAt(Folder).Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            var name = file[..^5];
            try
            {
                var design = TreeDesign.Parse(name, Godot.FileAccess.GetFileAsString(Folder + file));
                var unknown = design.Blocks.Select(b => b.Block).Distinct().Where(id => !content.Blocks.TryGet(id, out _)).ToList();
                if (unknown.Count > 0)
                    GD.PushWarning($"Tree design {file} uses unknown blocks ({string.Join(", ", unknown)}); they're left out.");
                designs.Add(design);
            }
            catch (FormatException e)
            {
                GD.PushWarning($"Tree design {file} can't be read, so it's skipped: {e.Message}");
            }
        }
        if (designs.Count > 0)
            GD.Print($"Tree designs: {designs.Count} loaded from {Folder} ({string.Join(", ", designs.Select(d => d.Name))})");
        return designs;
    }

    /// <summary>Saves a design as <c>{name}.json</c>, replacing any design of that name.</summary>
    public static void SaveAs(string name, TreeDesign design)
    {
        var folder = ProjectSettings.GlobalizePath(Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".json"), design.ToJson());
    }

    /// <summary>Saves a new design as <c>{grows}_{n}.json</c> with the first free number. Returns its name.</summary>
    public static string Save(TreeDesign design)
    {
        var folder = ProjectSettings.GlobalizePath(Folder);
        Directory.CreateDirectory(folder);
        var n = 1;
        while (File.Exists(Path.Combine(folder, $"{design.Grows}_{n}.json")))
            n++;
        var name = $"{design.Grows}_{n}";
        File.WriteAllText(Path.Combine(folder, name + ".json"), design.ToJson());
        return name;
    }
}
