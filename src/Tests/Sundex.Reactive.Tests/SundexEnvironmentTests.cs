namespace Sundex.Reactive.Tests;

public class SundexEnvironmentTests
{
    [Fact]
    public void ProbeParsesRenamesClampsAndRejects()
    {
        string[][] variables =
        [
            ["SUNDEX_RESOLUTION", "1920x1080"],
            ["SUNDEX_CAPTURE", @"60:C:\shots\a.png"],
            ["SUNDEX_VULKAN_DISABLE", "rebar, bogus"],
            ["SUNDEX_RTGI_FG_DIST", "500"],
            ["SUNDEX_MAXIMIZE", "yes"],
            ["SUNDEX_RT_DEBUG", "Normals"],
            ["SUNDEX_VSYNC", "sometimes"],
            ["SUNDEX_EXIT_AFTER", "abc"]
        ];

        try
        {
            foreach (var pair in variables) Environment.SetEnvironmentVariable(pair[0], pair[1]);
            SundexEnvironment.Probe();

            Assert.Equal((1920, 1080), SundexEnvironment.Resolution);
            Assert.Equal((60, @"C:\shots\a.png"), SundexEnvironment.Capture);
            Assert.Equal(["rebar"], SundexEnvironment.DisabledFeatures);
            Assert.Equal(125, SundexEnvironment.RtGiFinalGatherDistance);
            Assert.True(SundexEnvironment.Maximize);
            Assert.Equal("normals", SundexEnvironment.RtDebug);
            Assert.Null(SundexEnvironment.VSync);
            Assert.Null(SundexEnvironment.ExitAfter);
            Assert.Contains(("SUNDEX_VULKAN_DISABLE", "rebar, bogus"), SundexEnvironment.Set);
            string[] warned = ["SUNDEX_VULKAN_DISABLE is now", "SUNDEX_VULKAN_DISABLE='rebar, bogus' has unknown",
                "SUNDEX_RTGI_FG_DIST='500' is clamped", "SUNDEX_VSYNC='sometimes' is ignored", "SUNDEX_EXIT_AFTER='abc' is ignored"];
            foreach (var start in warned) Assert.Contains(SundexEnvironment.Warnings, warning => warning.StartsWith(start));
        }
        finally
        {
            foreach (var pair in variables) Environment.SetEnvironmentVariable(pair[0], null);
            SundexEnvironment.Probe();
        }
    }
}
