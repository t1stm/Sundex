using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Editor.Mcp;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        [McpServerTool(ReadOnly = true), Description("What level is open, how large it is, what's in it, and where the ground is.")]
        public Task<string> level_info() => Do(() =>
        {
            var level = Level;
            var spawn = level.Spawn;
            return new
            {
                level.Name, folder = level.FolderPath, unsavedChanges = scene._undo.IsDirty, level.Generator, level.Seed,
                size = level.Bounds is { } b ? new { min = b.MinWorld, max = b.MaxWorld, outside = level.Outside } : (object)"endless",
                heightRange = level.HeightRange, treeLine = level.TreeLine, snowLine = level.SnowLine,
                spawn = new { spawn.Position, groundHeight = MathF.Round(GroundAt(spawn.Position.X, spawn.Position.Y), 2) },
                counts = EntityKind.Everything.ToDictionary(k => k.Name, k => k.All(level).Count()), prefabInstances = level.PrefabInstances.Count,
                editedChunks = level.ChunkCount, level.Environment.Time, level.Environment.Season, graphicsPreset = scene._state.GraphicsPreset.Peek
            };
        });

        [McpServerTool, Description("Starts a new, empty level in place of the open one, which every agent and the user then sees. Refuses when there are unsaved changes, unless told to drop them.")]
        public Task<string> new_level(string name,
            [Description("Flat: level ground at height 0. Forest: generated hills with woods.")] LevelGenerator generator = LevelGenerator.Flat,
            [Description("Metres from west to east, a multiple of 32, 0 for endless")] int width = 512,
            [Description("Metres from north to south, a multiple of 32, 0 for endless")] int depth = 512,
            int seed = 1337,
            [Description("Base: the generated ground goes on outside. Void: nothing is there.")] LevelOutside outside = LevelOutside.Base,
            float minHeight = Level.MinSculptHeight, float maxHeight = Level.MaxSculptHeight,
            bool dropUnsavedChanges = false) => Do(() =>
        {
            GuardUnsaved(dropUnsavedChanges);
            var spawn = generator == LevelGenerator.Forest ? new World(seed).SpawnPosition : Vector2.Zero;
            LevelBounds? bounds = null;
            if (width > 0 && depth > 0)
            {
                var chunks = new Vector2i(Math.Clamp((width + LevelChunk.Side - 1) / LevelChunk.Side, 1, 128), Math.Clamp((depth + LevelChunk.Side - 1) / LevelChunk.Side, 1, 128));
                var min = new Vector2i((int)MathF.Floor(spawn.X / LevelChunk.Side), (int)MathF.Floor(spawn.Y / LevelChunk.Side)) - chunks / 2;
                bounds = new LevelBounds(min, min + chunks);
            }
            if (maxHeight <= minHeight + 1f) throw new ArgumentException("'maxHeight' has to be above 'minHeight'.");
            scene.SwitchLevel(new Level
            {
                Name = name, Generator = generator, Seed = seed, Bounds = bounds, Outside = outside, HeightRange = new LevelHeightRange(minHeight, maxHeight), Spawn = new LevelSpawn(spawn)
            });
            _edits.Clear();
            return new { name, min = bounds?.MinWorld, max = bounds?.MaxWorld };
        });

        [McpServerTool, Description("Opens a level folder or .snx.lvl file in place of the open level. Refuses when there are unsaved changes, unless told to drop them.")]
        public Task<string> open_level(string path, bool dropUnsavedChanges = false) => Do(() =>
        {
            GuardUnsaved(dropUnsavedChanges);
            var level = LevelFile.Load(path);
            scene.SwitchLevel(level);
            if (level.FolderPath is { } folder) EditorSession.AddRecent(folder);
            _edits.Clear();
            return new { level.Name };
        });

        [McpServerTool, Description("Saves the level to its folder, or to another one. A level that was never saved needs a folder. In a session that somebody else hosts it saves a copy on this computer and never on theirs, and the first time that needs a folder.")]
        public Task<string> save_level([Description("Full path. The folder is made when it isn't there.")] string? folder = null) => Do(() =>
        {
            folder ??= scene.SaveFolder ?? throw new ArgumentException("The level has no folder yet. Give one.");
            if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Give a full path.");
            if (folder != scene.SaveFolder && Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
                throw new ArgumentException($"{folder} isn't empty. Give a new folder.");
            scene.WriteLevel(folder);
            scene.SyncAllUiState();
            return new { saved = folder };
        });

        [McpServerTool, Description("Renames the level.")]
        public Task<string> rename_level(string name) => Do(() =>
        {
            if (scene.IsGuest) throw new InvalidOperationException("The level is another person's, who hosts the session. Only they can rename it.");
            Level.Name = name;
            scene._state.LevelTitle.Value = name;
            return new { name };
        });

        [McpServerTool(ReadOnly = true), Description("Checks the level for problems such as missing assets, colliders that don't work and floors without collision, and estimates the memory of its textures.")]
        public Task<string> validate_level([Description("List the unused assets too")] bool listUnused = false) => Do(() =>
        {
            var report = scene.RunPreflightValidation(showStatus: false);
            return new { report.ErrorCount, report.WarningCount, issues = report.Issues.Take(100), textureMegabytes = report.EstimatedTextureVramBytes >> 20, unusedAssetCount = report.OrphanedAssets.Count, unusedAssets = listUnused ? report.OrphanedAssets : null };
        });

        [McpServerTool, Description("Exports the level for a game: to a folder, or to one .snx.lvl file with 'pack'.")]
        public Task<string> export_level(string path, bool pack = true,
            [Description("Bring the assets of shared libraries along")] bool standalone = true, bool leaveOutUnused = true) => Do(() =>
        {
            var report = scene.RunPreflightValidation(showStatus: false);
            if (report.HasErrors) throw new InvalidOperationException($"The level has errors: {string.Join("; ", report.Issues.Where(i => i.Severity == ValidationSeverity.Error).Take(10).Select(i => i.Message))}");
            if (File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()) throw new ArgumentException($"{path} is there already. Give a new one.");
            var result = LevelExporter.Export(Level, scene._objects.GetAssetsRoot(Level), path, new LevelExportOptions
            {
                Mode = standalone ? LevelExportMode.Standalone : LevelExportMode.Thin, PackSingleArchive = pack, PruneOrphanedAssets = leaveOutUnused
            });
            return new { result.OutputPath, result.EntryCount, result.TotalBytes, result.PrunedOrphans };
        });

        [McpServerTool, Description("Bakes something: 'navmesh' (where agents can walk), 'probes' (reflections of interiors, after adding probe entities), 'hlod' (merged far models of a saved level) or 'terrain' (turns a generated level with fixed bounds into plain edited ground).")]
        public Task<string> bake(string what, CancellationToken cancelled = default) => InBackground("bake", new { what }, () => Bake(what, CancellationToken.None), cancelled);

        private async Task<string> Bake(string what, CancellationToken cancelled)
        {
            switch (what)
            {
                case "navmesh":
                    await scene.OnMainThread(() =>
                    {
                        if (scene._state.NavBaking.Peek) throw new InvalidOperationException("The navigation mesh is being baked already.");
                        scene.BakeNavMeshAsync(dirtyOnly: false);
                        return 0;
                    });
                    while (await scene.OnMainThread(() => scene._state.NavBaking.Peek)) await Task.Delay(200, cancelled);
                    return await Do(() => new { result = scene._state.NavStatusText.Peek });
                case "probes":
                    return await Do(() =>
                    {
                        if (Level.Probes.Count == 0) throw new InvalidOperationException("The level has no probes.");
                        if (scene._simulating) throw new InvalidOperationException("The user is simulating physics. Try again later.");
                        return new { baked = scene._runtime.BakeProbes() };
                    });
                case "hlod":
                    var folder = await scene.OnMainThread(() => Level.FolderPath ?? throw new InvalidOperationException("Save the level first."));
                    var result = await Task.Run(() => HlodBaker.BakeLevel(folder), cancelled);
                    return McpJson.Write(new { result.CellsBaked, result.TotalSourceTriangles, result.TotalHlodTriangles });
                case "terrain":
                    return await Do(() =>
                    {
                        if (!CanBake(Level)) throw new InvalidOperationException("Only a generated level with fixed bounds can be baked.");
                        var depth = scene._undo.Count;
                        scene.BakeCurrentLevel();
                        return new { edit = TakeOver(depth) };
                    });
                default: throw new ArgumentException("'what' is navmesh, probes, hlod or terrain.");
            }
        }

        // ---- Environment and graphics ----

        [McpServerTool(ReadOnly = true), Description("Time of day, season, weather, wind, haze, clouds and exposure of the level.")]
        public Task<string> get_environment() => Do(() => Level.Environment);

        [McpServerTool, Description("Changes fields of the environment, see describe(\"environment\"): time 0..24, season (0 winter, 1 spring, 2 summer, 3 autumn, in between works), weather, windStrength, hazeDensity (0.0005 is a clear day), cloudCoverage, exposureEv, bloomIntensity and more. 'sky' is a preset: Clear sky, Partly cloudy, Dramatic cumulus or Overcast. Everyone sees it.")]
        public Task<string> set_environment(Dictionary<string, JsonElement>? fields = null, string? sky = null) => Do(() =>
        {
            var before = Level.Environment;
            var after = before;
            if (sky is not null)
            {
                if (sky is not ("Clear sky" or "Partly cloudy" or "Dramatic cumulus" or "Overcast")) throw new ArgumentException("'sky' is Clear sky, Partly cloudy, Dramatic cumulus or Overcast.");
                after = WithSky(after, sky);
            }
            if (fields is not null) after = (LevelEnvironment)McpJson.Patched(after, typeof(LevelEnvironment), Items([fields])[0]);
            after = Clamped(after);
            if (after == before) return new { edit = 0, environment = after };
            var command = new EnvironmentEditCommand(scene._runtime, before, after, EnvironmentChanged);
            command.Redo();
            return new { edit = Commit("Edit environment", [command]), environment = after };
        });

        private void EnvironmentChanged()
        {
            scene._state.SyncEnvironmentFromLevel(Level, scene._runtime.DayNight);
            scene.RefreshGraphicsUi();
        }

        [McpServerTool(ReadOnly = true), Description("The graphics settings of the editor: presets, and every option with its choices.")]
        public Task<string> get_graphics() => Do(() =>
        {
            scene.RefreshGraphicsUi();
            return new
            {
                preset = scene._state.GraphicsPreset.Peek, presets = QualityPresets.Select(p => p.Name),
                options = scene._state.GraphicsOptions.Peek.Select(o => new
                {
                    o.Id, o.Label, value = o.Picked.Peek, choices = o.Range is { } r ? (object)$"{r.Min}% to {r.Max}%" : o.Choices, note = o.Note.Peek.Length > 0 ? o.Note.Peek : null
                })
            };
        });

        [McpServerTool, Description("Changes how the editor draws, for the user as well as for screenshots: a preset (Potato, Low, Medium, High, Ultra), then options by id, {\"rayTracedLighting\": \"High\"}. They're the user's own settings, not part of the level, so change them only when asked to.")]
        public async Task<string> set_graphics(string? preset = null, Dictionary<string, string>? options = null, [Description("Back to the defaults first")] bool reset = false)
        {
            if (reset) await Applied(() => scene._state.OnResetGraphics!());
            if (preset is not null)
            {
                if (!QualityPresets.Any(p => p.Name == preset)) throw new ArgumentException($"Presets: {string.Join(", ", QualityPresets.Select(p => p.Name))}.");
                await Applied(() => scene._state.OnPickGraphicsPreset!(preset));
            }
            foreach (var (id, choice) in options ?? [])
                await Applied(() =>
                {
                    var option = scene._state.GraphicsOptions.Peek.FirstOrDefault(o => o.Id == id)
                                 ?? throw new ArgumentException($"There's no option '{id}'. Options: {string.Join(", ", scene._state.GraphicsOptions.Peek.Select(o => o.Id))}.");
                    if (option.Range is null && !option.Choices.Contains(choice)) throw new ArgumentException($"Choices of {id}: {string.Join(", ", option.Choices)}.");
                    scene._state.OnPickGraphics!(option, choice);
                });
            return await get_graphics();

            // The editor applies them a little later, after it said so on screen.
            async Task Applied(Action pick)
            {
                await scene.OnMainThread(() =>
                {
                    pick();
                    return 0;
                });
                await Task.Delay(400);
            }
        }

        private void GuardUnsaved(bool drop)
        {
            if (scene._undo.IsDirty && !drop) throw new InvalidOperationException($"'{Level.Name}' has unsaved changes. Save it first, or pass dropUnsavedChanges.");
        }
    }
}
