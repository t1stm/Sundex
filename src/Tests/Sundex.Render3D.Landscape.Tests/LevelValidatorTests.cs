using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelValidatorTests
{
    [Fact]
    public void LevelValidator_ReportsErrorsAndWarnings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-validator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, LevelFile.AssetsDirName));
        try
        {
            // Orphaned file in Assets/
            File.WriteAllBytes(Path.Combine(tempDir, LevelFile.AssetsDirName, "unused.snx.mesh"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(tempDir, LevelFile.AssetsDirName, "leaves.ktx2"), [1, 2, 3]);

            var level = new Level
            {
                Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2)),
                Outside = LevelOutside.Void,
                Generator = LevelGenerator.Forest,
                Spawn = new LevelSpawn(new Vector2(500f, 500f)) // outside void bounds!
            };
            level.Imports.Add(new LevelImport("../missing.snx.lib", "missing"));
            level.Objects.Add(new LevelObject { Name = "Ghost", Mesh = "Assets/does_not_exist.snx.mesh" });
            level.Decals.Add(new LevelDecal { Name = "Leaves", AlbedoTexture = "Assets/leaves.ktx2" });

            var report = LevelValidator.Validate(level, tempDir);
            Assert.True(report.HasErrors);
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Imports");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Asset");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Spawn");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Warning && i.Category == "Assets");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Warning && i.Category == "Terrain");
            Assert.Single(report.OrphanedAssets);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
