using System.Runtime.CompilerServices;

namespace Sundex.Render3D.Landscape.Tests;

internal static class EditorTestData
{
    // The editor clears its crash-recovery marker as it shuts down. In the real data folder, that would be the marker
    // of an editor someone has open with unsaved work.
    [ModuleInitializer]
    internal static void UseOwnFolder() => Environment.SetEnvironmentVariable("SUNDEX_EDITOR_DATA",
        Path.Combine(Path.GetTempPath(), $"sundex-editor-tests-{Environment.ProcessId}"));
}
