using System.Reflection;

namespace SE2SaveEditor.Core;

/// <summary>
/// Build/version info shared by the CLI and the GUI. The version itself comes
/// from Directory.Build.props at the repo root (single source of truth); the
/// SDK appends the git commit hash to the informational version when building
/// inside a git work tree.
/// </summary>
public static class BuildInfo
{
    /// <summary>Informational version of this build, e.g. "1.0.0" or "1.0.0+&lt;commit&gt;".</summary>
    public static string Version
    {
        get
        {
            var asm = typeof(BuildInfo).Assembly;
            var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(v)) return v;
            return asm.GetName().Version?.ToString() ?? "0.0.0";
        }
    }
}