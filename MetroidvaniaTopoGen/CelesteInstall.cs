using System.Reflection;
using System.Runtime.Loader;

namespace MetroidvaniaTopoGen;

/// <summary>Loads the game's assemblies from the user's own install when they are not next to this program.</summary>
public static class CelesteInstall
{
    public static void Use(string? chosenFolder)
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Celeste.dll")) && chosenFolder == null) return;

        string folder = Find(chosenFolder);
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (string extension in new[] { ".dll", ".exe" })
            {
                string path = Path.Combine(folder, name.Name + extension);
                if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
            }
            return null;
        };
    }

    private static bool IsInstall(string folder) =>
        File.Exists(Path.Combine(folder, "Celeste.dll")) || File.Exists(Path.Combine(folder, "Celeste.exe"));

    private static string Find(string? chosenFolder)
    {
        if (chosenFolder != null)
            return IsInstall(chosenFolder)
                ? Path.GetFullPath(chosenFolder)
                : throw new InvalidOperationException($"Celeste was not found in '{chosenFolder}'.");

        var candidates = new List<string?> { Environment.GetEnvironmentVariable("CELESTE_DIR") };
        for (DirectoryInfo? parent = new(AppContext.BaseDirectory); parent != null; parent = parent.Parent) candidates.Add(parent.FullName);
        candidates.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Celeste");
        candidates.Add(@"C:\Program Files\Epic Games\Celeste");
        string? found = candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && IsInstall(c));
        return found != null
            ? Path.GetFullPath(found)
            : throw new InvalidOperationException("Celeste was not found. Give its folder with --celeste \"C:\\path\\to\\Celeste\".");
    }
}
