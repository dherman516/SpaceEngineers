using System.IO;
using System.Reflection;

namespace SE2SaveEditor.Core;

// ============================================================================
// CoreEnv - shared runtime environment for the save engine.
//   * GameDir: folder holding the game DLLs the offline serializer stack needs.
//   * ComponentErrors: counter for per-component reflection misses (reported once).
//   * Info/Error: pluggable logging so the CLI prints to the console and the GUI
//     can capture output into its log pane.
// ============================================================================

public static class CoreEnv
{
    public static string GameDir = @"D:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2";
    public static int ComponentErrors;

    public static Action<string> Info = Console.WriteLine;
    public static Action<string> Error = Console.Error.WriteLine;

    private static bool _resolverHooked;

    /// <summary>Point the engine at a game folder and hook the assembly resolver once.</summary>
    public static void Initialize(string gameDir = null)
    {
        if (!string.IsNullOrEmpty(gameDir)) GameDir = gameDir;
        if (_resolverHooked) return;
        _resolverHooked = true;
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            var name = new AssemblyName(e.Name).Name;
            var path = Path.Combine(GameDir, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
    }
}
