using System.Runtime.CompilerServices;

// Test seams (WorkspaceStrategyFiles.FaultSeam) stay internal; only the test assemblies see them.
[assembly: InternalsVisibleTo("WLStyle.Studio.Editor.Tests")]
[assembly: InternalsVisibleTo("QuantConnect.WLStyle.Studio.Tests")]
