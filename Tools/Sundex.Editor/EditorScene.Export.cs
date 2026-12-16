using System.Globalization;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Sundex.Components.Panels;
using Sundex.Render3D.Landscape.Levels;
using Image = SixLabors.ImageSharp.Image;

namespace Sundex.Editor;

// Preflight validation and exporting the level, Thin or Standalone, with a clean preview image.
public sealed partial class EditorScene
{
    private PendingExport? _pendingPreviewExport;

    private sealed record PendingExport(string OutPath, bool PackArchive, bool PreviewFromSpawn);

    private void WireExportCallbacks()
    {
        _state.OnRunValidation = () => RunPreflightValidation(showStatus: true);
        _state.OnExportLevel = PromptExportLevel;
    }

    private LevelValidationReport RunPreflightValidation(bool showStatus)
    {
        var report = LevelValidator.Validate(ActiveLevel, _objects.GetAssetsRoot(ActiveLevel), runtime: _runtime);
        var rows = new List<ValidationIssueRow>(report.Issues.Count);
        foreach (var issue in report.Issues)
            rows.Add(new ValidationIssueRow(
                issue.Severity == ValidationSeverity.Error ? "ERR" : "WARN",
                issue.Category,
                issue.Message,
                issue.Severity == ValidationSeverity.Error));
        _state.ValidationIssues.Value = rows;
        _state.ValidationSummary.Value = report.Issues.Count == 0
            ? "Preflight OK: 0 errors, 0 warnings"
            : $"{report.ErrorCount} error(s), {report.WarningCount} warning(s)";
        var vramMb = report.EstimatedTextureVramBytes / (1024.0 * 1024.0);
        _state.ValidationVramText.Value = string.Create(CultureInfo.InvariantCulture,
            $"Est. texture VRAM: {vramMb:F1} MB   Orphans: {report.OrphanedAssets.Count}");
        if (showStatus)
            _state.StatusMessage.Value = _state.ValidationSummary.Peek;
        return report;
    }

    private byte[]? CaptureCleanFramePng(Vector2i size)
    {
        if (size.X <= 0 || size.Y <= 0) return null;
        try
        {
            var raw = new byte[size.X * size.Y * 4];
            Runtime.Device.ReadPixels(new Box2i(0, 0, size.X, size.Y), raw);
            using var img = Image.LoadPixelData<Rgba32>(raw, size.X, size.Y);
            img.Mutate(ctx => ctx.Resize(512, 288));
            using var ms = new MemoryStream();
            img.SaveAsPng(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private void PromptExportLevel()
    {
        var report = RunPreflightValidation(showStatus: false);
        if (report.HasErrors)
        {
            _state.RightTab.Value = "validate";
            MessageDialog.Show(_ui, _overlay, "Export blocked by preflight errors",
                $"Fix {report.ErrorCount} validation error(s) in the Validate tab before exporting.");
            return;
        }

        var packArchive = _state.ExportPackArchive.Peek;
        var defaultName = SanitizeFolderName(ActiveLevel.Name) + (packArchive ? LevelFile.BundleExtension : "");
        var startDir = ActiveLevel.FolderPath is { } f ? Path.GetDirectoryName(f) : Environment.CurrentDirectory;

        if (packArchive)
        {
            EditorDialogs.ShowFileSave(_ui, _overlay, defaultName, [LevelFile.BundleExtension], "Export", startDir,
                "Export .snx.lvl bundle", outPath => QueueCleanExport(outPath, packArchive: true));
        }
        else
        {
            EditorDialogs.ShowFolderSave(_ui, _overlay, SanitizeFolderName(ActiveLevel.Name), startDir,
                outDir => QueueCleanExport(outDir, packArchive: false));
        }
    }

    // Defers export by one frame so RenderOffscreen captures a clean UI-free, gizmo-free preview.png inside the open frame.
    private void QueueCleanExport(string outPath, bool packArchive)
    {
        Simulate(false);
        _pendingPreviewExport = new PendingExport(outPath, packArchive, _state.ExportPreviewFromSpawn.Peek);
        _state.StatusMessage.Value = "Capturing clean preview and exporting...";
    }

    private void FinishPendingExport(PendingExport pending, byte[]? preview)
    {
        try
        {
            var opts = new LevelExportOptions
            {
                Mode = _state.ExportStandalone.Peek ? LevelExportMode.Standalone : LevelExportMode.Thin,
                PackSingleArchive = pending.PackArchive,
                PruneOrphanedAssets = _state.ExportPruneOrphans.Peek,
                PreviewPngBytes = preview
            };
            var res = LevelExporter.Export(ActiveLevel, _objects.GetAssetsRoot(ActiveLevel), pending.OutPath, opts);
            var kb = res.TotalBytes / 1024.0;
            _state.StatusMessage.Value = string.Create(CultureInfo.InvariantCulture,
                $"Exported {opts.Mode} ({res.EntryCount} entries, {kb:F0} KB, pruned {res.PrunedOrphans})");
            ShowToast(_state.StatusMessage.Peek, ToastSeverity.Success);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            Logger.Error(ex, "Level export to '{Path}' failed", pending.OutPath);
            MessageDialog.Show(_ui, _overlay, "Export failed", ex.Message);
        }
    }
}
