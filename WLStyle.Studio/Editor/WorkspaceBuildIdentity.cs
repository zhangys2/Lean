namespace WLStyle.Studio.Editor;

/// <summary>
/// Fixed identity of a workspace run build. No Lean assembly uses this name, so the launcher can
/// never bind a workspace run to a different assembly's bytes, and every run build is
/// distinguishable from the configured catalog build.
/// </summary>
public static class WorkspaceBuildIdentity
{
    public const string AssemblyName = "WLStyle.Workspace.Strategy";
    public const string AssemblyFileName = AssemblyName + ".dll";
    public const string SymbolsFileName = AssemblyName + ".pdb";

    /// <summary>Run builds compile in Release, matching the launcher's own configuration.</summary>
    public const string Configuration = "Release";
}
