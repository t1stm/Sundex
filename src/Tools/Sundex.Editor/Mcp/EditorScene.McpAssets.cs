using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Sundex.Cook;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Image = SixLabors.ImageSharp.Image;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        private static readonly string[] AudioExtensions = [".ogg", ".wav", ".mp3", ".flac"];
        private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".tga", ".bmp", ".ktx2"];

        private readonly Cc0Library _library = new(Path.Combine(EditorSession.DataFolder, "cc0"));
        // Cooking uses every core by itself.
        private readonly SemaphoreSlim _cooking = new(Math.Clamp(Environment.ProcessorCount / 4, 2, 6));

        [McpServerTool(ReadOnly = true), Description("The models, prefabs, textures and sounds the level can use, with size in metres and triangles of models and how many objects use each.")]
        public Task<string> list_assets(
            [Description("mesh, prefab, texture or audio")] string kind = "mesh", string? search = null, int limit = 100, int offset = 0) => Do(() =>
        {
            var runtime = scene._runtime;
            var paths = kind switch
            {
                "mesh" => runtime.EnumerateAssets(CookedMesh.FileExtension, CookedMesh.LegacyFileExtension),
                "prefab" => runtime.DiscoverPrefabs(),
                "texture" => runtime.EnumerateAssets(".ktx2"),
                "audio" => runtime.EnumerateAssets(AudioExtensions),
                _ => throw new ArgumentException("'kind' is mesh, prefab, texture or audio.")
            };
            if (search is not null) paths = paths.FindAll(p => p.Contains(search, StringComparison.OrdinalIgnoreCase));
            var uses = Level.Objects.GroupBy(o => o.Mesh).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            return new
            {
                total = paths.Count,
                assets = paths.Skip(offset).Take(Math.Clamp(limit, 1, 500)).Select(path => kind == "mesh" ? Describe(path, uses.GetValueOrDefault(path)) : new { path })
            };
        });

        [McpServerTool(ReadOnly = true), Description("Small pictures of models side by side, in the order given from left to right and top to bottom. Up to 24.")]
        public async Task<CallToolResult> preview_assets(string[] paths)
        {
            var meshes = await scene.OnMainThread(() => paths.Take(24).Select(path =>
            {
                var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                using var stream = scene._runtime.OpenAsset(path);
                var mesh = CookedMesh.Read(stream);
                foreach (var uri in mesh.Materials.Select(m => m.BaseColorTexture).OfType<string>())
                {
                    var file = Path.ChangeExtension(Uri.UnescapeDataString(uri), ".ktx2");
                    var sibling = ResolveSiblingAsset(path, file);
                    if (!scene._runtime.AssetExists(sibling)) continue;
                    using var texture = scene._runtime.OpenAsset(sibling);
                    using var copy = new MemoryStream();
                    texture.CopyTo(copy);
                    files[file] = copy.ToArray();
                }
                return (Mesh: mesh, Files: files);
            }).ToArray());
            const int cell = 256;
            var pictures = await Task.Run(() => meshes.Select(m => (Image?)Image.LoadPixelData<Rgba32>(
                ThumbnailRenderer.RenderMeshPreview(m.Mesh, cell, cell, name => m.Files.TryGetValue(name, out var bytes) ? new MemoryStream(bytes, writable: false) : null), cell, cell)).ToArray());
            return Sheet(pictures, string.Join('\n', paths.Take(24).Select((p, i) => $"{i + 1}. {p}")));
        }

        [McpServerTool, Description("Deletes models of the level that nothing uses, with their textures.")]
        public Task<string> delete_assets(string[] paths) => Do(() => paths.Select(path => new { path, result = scene.DeleteUnusedAsset(path, out var isDeleted), isDeleted }).ToArray());

        [McpServerTool, Description("Adds or removes a shared asset library: a folder or a .snx.lib file, whose assets the level can use as $alias/...")]
        public Task<string> set_library(string path, string? alias = null, bool remove = false) => Do(() =>
        {
            if (scene.IsGuest) throw new InvalidOperationException("Only the host of the session can change the level's libraries.");
            if (remove) Level.Imports.RemoveAll(i => i.Path == path || i.Alias == alias && alias is not null);
            else if (Directory.Exists(path) || File.Exists(path)) Level.Imports.Add(new LevelImport(Level.FolderPath is { } folder ? Path.GetRelativePath(folder, path).Replace('\\', '/') : path, alias));
            else throw new ArgumentException($"There's no {path}.");
            scene._runtime.InvalidateAssetResolver();
            scene.ShareEdit([LevelPatch.ImportsKey]);
            Stale();
            return new { libraries = Level.Imports };
        });

        // ---- Free assets ----

        [McpServerTool(ReadOnly = true), Description("Searches free (CC0) photoscanned models, tiling textures and decals of Poly Haven and ambientCG, most popular first, and shows a sheet of pictures in the same order. Free sounds come from Openverse, without pictures; it allows few searches a day, so make each count. Use one or two plain words: \"bench\", \"roof tiles\", \"cobblestone\", \"fern\". An empty query lists all.")]
        public async Task<CallToolResult> search_cc0(
            [Description("model, texture, decal or sound")] string kind, string query = "", int limit = 16, int offset = 0, bool pictures = true, CancellationToken cancelled = default)
        {
            var found = await _library.SearchAsync(kind, query, cancelled);
            var page = found.Skip(offset).Take(Math.Clamp(limit, 1, pictures ? 30 : 200)).ToArray();
            var text = McpJson.Write(new
            {
                total = found.Count,
                results = page.Select(a => new { a.Id, a.Name, sizeMetres = a.SizeMetres, a.Triangles, a.Seconds, tags = string.Join(' ', a.Tags.Take(8)) })
            });
            if (!pictures || page.Length == 0 || kind == "sound") return new CallToolResult { Content = [new TextContentBlock { Text = text }] };
            var images = await Task.WhenAll(page.Select(async asset =>
            {
                if (await _library.PreviewAsync(asset, cancelled) is not { } bytes) return null;
                try
                {
                    return (Image?)Image.Load<Rgba32>(bytes);
                }
                catch (ImageFormatException)
                {
                    return null;
                }
            }));
            return Sheet(images, text);
        }

        // Clients give up on a call after a minute, but large models take longer.
        private static readonly TimeSpan ImportWait = TimeSpan.FromSeconds(45);
        private readonly ConcurrentDictionary<string, Task<object>> _imports = new();

        /// <summary>An asset for <c>import_cc0</c>.</summary>
        public sealed class Cc0Import
        {
            [Description("Such as polyhaven:boulder_01 or ambientcg:PavingStones128")] public string Id { get; init; } = "";
            [Description("object, ground, texture or sound. By the kind of asset if left out.")] public string? As { get; init; }
            [Description("1k, 2k or 4k. 1k is enough for props, 2k for ground.")] public string Resolution { get; init; } = "1k";
            [Description("Models that hold several things (sets of rocks, plants, modular walls): one mesh for each, instead of all as one")] public bool Split { get; init; }
            [Description("Name of the ground material")] public string? Name { get; init; }
        }

        [McpServerTool, Description("Downloads free assets from search_cc0 into the level. Ask for all you need in one call: they load side by side. as \"object\" gives mesh paths for create_entities and scatter; as \"ground\" adds a ground material to paint with; as \"texture\" gives texture paths, for decals and roads; a sound gives the path of a clip for audio emitters. Models are cooked in several levels of detail. What isn't ready after 45 seconds goes on loading: ask for it again later.")]
        public async Task<string> import_cc0(Cc0Import[] assets, CancellationToken cancelled = default)
        {
            if (assets.Length == 0) throw new ArgumentException("Name at least one asset.");
            var results = await Task.WhenAll(assets.Select(async asset =>
            {
                var key = $"{asset.Id} {asset.As} {asset.Resolution} {asset.Split} {asset.Name}";
                try
                {
                    var result = await _imports.GetOrAdd(key, _ => ImportCc0(asset, CancellationToken.None)).WaitAsync(ImportWait, cancelled);
                    _imports.TryRemove(key, out _);
                    return new JsonObject { ["id"] = asset.Id, ["result"] = McpJson.ToNode(result) };
                }
                catch (TimeoutException) when (_imports.TryGetValue(key, out var import) && !import.IsCompleted)
                {
                    return new JsonObject { ["id"] = asset.Id, ["loading"] = "Not ready yet. Go on with something else and ask for it again the same way." };
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancelled.IsCancellationRequested)
                {
                    _imports.TryRemove(key, out _);
                    return new JsonObject { ["id"] = asset.Id, ["error"] = ex.Message };
                }
            }));
            if (Array.TrueForAll(results, r => r.ContainsKey("error")))
                throw new InvalidOperationException(string.Join(' ', results.Select(r => $"{r["id"]}: {r["error"]}")));
            return McpJson.Write(results);
        }

        private async Task<object> ImportCc0(Cc0Import asset, CancellationToken cancelled)
        {
            var (id, use, resolution) = (asset.Id, asset.As, asset.Resolution);
            if (use == "sound" || id.StartsWith("openverse:", StringComparison.OrdinalIgnoreCase))
            {
                var sound = await _library.SoundAsync(id, cancelled);
                var clip = await Cooked(folder => Copied(sound, folder), cancelled);
                await RecordSource(id, [clip]);
                return new { clip };
            }
            if (use is null)
            {
                var models = await _library.SearchAsync("model", "", cancelled);
                use = models.Exists(m => m.Id == id) ? "object" : "ground";
            }
            if (use == "object")
            {
                var file = await _library.ModelAsync(id, resolution, cancelled);
                var parts = await Task.Run(() => Cc0Library.Prepare(file, asset.Split), cancelled);
                var meshes = await CookModels(parts, cancelled);
                await RecordSource(id, meshes);
                return await scene.OnMainThread(() => new { meshes = meshes.Select(m => Describe(m, 0)).ToArray() });
            }
            if (use is not ("ground" or "texture")) throw new ArgumentException("'as' is object, ground or texture.");

            var maps = await _library.TextureAsync(id, resolution, cancelled);
            var (albedo, normal, orm, height) = await CookMaps(maps, cancelled);
            await RecordSource(id, [albedo, normal, orm, height]);
            if (use == "texture") return new { albedo, normal, orm, height, maps.HeightDepth, maps.TileMetres };
            var stone = SurfaceMaterialTable.CreateBuiltIns()[SurfaceMaterialTable.BuiltInStone]!;
            var settings = stone.Settings;
            if (height.Length > 0) settings = new SurfaceMaterialSettings(settings.Scale, settings.NoiseOctaves, settings.WarpStrength, maps.HeightDepth, settings.NormalIntensity);
            return await scene.OnMainThread<object>(() => PutMaterial(null, stone with
            {
                HeightTexture = height, Settings = settings,
                Name = asset.Name ?? id[(id.IndexOf(':') + 1)..], Variant = SurfaceMaterialVariant.Textured, AlbedoTexture = albedo, NormalTexture = normal, OrmTexture = orm,
                TileMeters = maps.TileMetres, Low = Vector3.One, High = Vector3.One, Accent = Vector3.One, Secondary = Vector3.One, Roughness = 1f, RoughnessHigh = 1f
            }));
        }

        [McpServerTool, Description("Imports a file from this computer: a .gltf or .glb model, an image as texture, or a sound. Only files that the user allowed you to use.")]
        public async Task<string> import_file(string path, [Description("Images: color, normal or data (roughness and the like)")] string imageKind = "color", CancellationToken cancelled = default)
        {
            if (!File.Exists(path)) throw new ArgumentException($"There's no file {path}.");
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".gltf" or ".glb")
            {
                var meshes = await CookModels([path], cancelled);
                return await Do(() => new { meshes = meshes.Select(m => Describe(m, 0)) });
            }
            if (ImageExtensions.Contains(extension))
                return McpJson.Write(new { texture = await Cooked(folder => SceneCooker.CookTexture(path, folder, imageKind == "color", imageKind == "normal"), cancelled) });
            if (!AudioExtensions.Contains(extension)) throw new ArgumentException($"Can't import {extension} files.");
            return McpJson.Write(new { clip = await Cooked(folder => Copied(path, folder), cancelled) });
        }

        private static string Copied(string file, string folder)
        {
            var copy = Path.Combine(folder, Path.GetFileName(file));
            File.Copy(file, copy, overwrite: true);
            return copy;
        }

        // ---- Building models ----

        [McpServerTool, Description("""
            Builds a model from simple parts and textures, and adds it to the level as a mesh: houses, church towers, walls, bridges, wells, market stalls, fences, signs, anything that search_cc0 doesn't have. Returns its path for create_entities, with its size.
            Model space: metres, Y up, the front faces +Z, and the origin should be at the bottom in the middle. Openings in walls make real windows with frames, panes, sills and shutters. Leave the room behind see-through panes open, as a closed box there keeps daylight out; light it after dark with Light Emitter objects at a small flame, 'nightOnly', and never with glowing panes, curtains or ceilings. Build a door that opens as an own model with its origin at the bottom of the hinge, leave its opening empty, and attach the 'door' graph. Textures run in real size over all parts.
            Real buildings have depth: a plinth (Box a little wider), corner stones, cornices, beams, gutters (Tube), chimneys, steps, awnings, dormers. Use about 20 to 60 parts for a house.
            Example house: {"name":"cottage","materials":[{"name":"plaster","texture":"ambientcg:Plaster003"},{"name":"tiles","texture":"ambientcg:RoofingTiles013A"},{"name":"wood","texture":"polyhaven:weathered_planks","color":"#8a7a66"}],"parts":[{"shape":"Walls","size":[9,3,6.5],"thickness":0.35,"openings":[{"fill":"Door","x":0,"y":0,"width":1,"height":2.1,"frame":"wood","trim":"wood"},{"x":-2.8,"y":0.9,"frame":"wood","shutters":"wood"},{"x":2.8,"y":0.9,"frame":"wood","shutters":"wood"},{"side":"Left","y":0.9,"frame":"wood"}]},{"shape":"Roof","material":"tiles","position":[0,3,0],"size":[9,3.2,6.5],"overhang":0.5,"thickness":0.15,"gableMaterial":"plaster"},{"shape":"Box","position":[2.5,4,-1],"size":[0.7,3,0.7]}]}
            """)]
        public Task<string> create_model(string name, ModelMaterial[] materials, ModelPart[] parts,
            [Description("The path of a mesh this one takes the place of, on every object that uses it: for improving a model")] string? replaces = null,
            [Description("1k or 2k")] string textureResolution = "1k", CancellationToken cancelled = default) =>
            InBackground("create_model", new { name, materials, parts, replaces, textureResolution }, () => BuildModel(name, materials, parts, replaces, textureResolution, CancellationToken.None), cancelled);

        private async Task<string> BuildModel(string name, ModelMaterial[] materials, ModelPart[] parts, string? replaces, string textureResolution, CancellationToken cancelled)
        {
            foreach (var material in materials)
                if (material.Name.Length == 0) throw new ArgumentException("Every material needs a name.");
            var finishes = await Task.WhenAll(materials.Select(async material => new ModelBuilder.Finish(material, material.Texture switch
            {
                null or "" => null,
                { } id when id.StartsWith("polyhaven:", StringComparison.OrdinalIgnoreCase) || id.StartsWith("ambientcg:", StringComparison.OrdinalIgnoreCase) => await _library.TextureAsync(id, textureResolution, cancelled),
                { } file when File.Exists(file) => new TextureMaps(Path.GetFullPath(file), null, null, 1f),
                { } other => throw new ArgumentException($"There's no texture '{other}'. It's an id from search_cc0, or a file.")
            })));
            var stem = Stem(name);
            // Named by its content, so that two agents can use the same name.
            var file = Path.Combine(EditorSession.DataFolder, "models", Guid.NewGuid().ToString("N")[..8], $"{stem}.gltf");
            var triangles = await Task.Run(() =>
            {
                var builder = new ModelBuilder(finishes);
                for (var i = 0; i < parts.Length; i++)
                    try
                    {
                        builder.Add(parts[i]);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new ArgumentException($"Part {i} ({parts[i].Shape}): {ex.Message}");
                    }
                builder.Write(file);
                return builder.Triangles;
            }, cancelled);
            var mesh = (await CookModels([file], cancelled))[0];
            foreach (var id in materials.Select(m => m.Texture).OfType<string>().Where(t => t.Contains(':')).Distinct()) await RecordSource(id, [mesh]);
            return await Do(() =>
            {
                var recipe = RecipeOf(mesh);
                Directory.CreateDirectory(Path.GetDirectoryName(recipe)!);
                File.WriteAllText(recipe, McpJson.Write(new Recipe(name, materials, parts, textureResolution)));
                var edit = 0;
                if (replaces is not null)
                {
                    var command = new EntitiesCommand(scene._runtime, "Replace mesh", Stale);
                    foreach (var obj in Level.Objects.FindAll(o => string.Equals(o.Mesh, replaces, StringComparison.OrdinalIgnoreCase)))
                        command.Apply(EntityKind.Named("object"), obj, obj with { Mesh = mesh });
                    if (command.Count > 0) edit = Commit(command.Description, [command]);
                }
                return new { mesh, triangles, bounds = BoundsOf(mesh), edit };
            });
        }

        internal sealed record Recipe(string Name, ModelMaterial[] Materials, ModelPart[] Parts, string TextureResolution);

        private string RecipeOf(string mesh) => Path.Combine(scene._objects.GetAssetsRoot(Level), ObjectManager.ModelRecipesDirName, $"{Path.GetFileName(mesh)}.json");

        private Recipe ReadRecipe(string mesh)
        {
            var file = RecipeOf(mesh);
            if (!File.Exists(file)) throw new ArgumentException($"There's no recipe of {mesh}. Only models of create_model have one.");
            return JsonSerializer.Deserialize<Recipe>(File.ReadAllText(file), McpJson.Options)!;
        }

        [McpServerTool(ReadOnly = true), Description("The materials and parts that create_model built a mesh from, numbered from 0 in their order. Change some with change_model.")]
        public Task<string> get_model(string mesh) => Do(() => ReadRecipe(mesh));

        [McpServerTool, Description("Changes a model of create_model without sending all of it again, and puts the new one in the place of the old on every object that uses it. With 'copyName' it makes a variant beside it instead, such as the same house in another colour.")]
        public Task<string> change_model(string mesh,
            [Description("Materials to change or add, by name: fields left out keep their value")] Dictionary<string, JsonElement>[]? materials = null,
            [Description("Fields of parts to change, by the part's number: {\"3\":{\"position\":[0,2,0]}}")] Dictionary<string, Dictionary<string, JsonElement>>? parts = null,
            [Description("Numbers of parts to leave out")] int[]? remove = null,
            [Description("Parts to add")] ModelPart[]? add = null, string? copyName = null, CancellationToken cancelled = default) =>
            InBackground("change_model", new { mesh, materials, parts, remove, add, copyName }, () => RebuildModel(mesh, materials, parts, remove, add, copyName), cancelled);

        private async Task<string> RebuildModel(string mesh, Dictionary<string, JsonElement>[]? materials, Dictionary<string, Dictionary<string, JsonElement>>? parts, int[]? remove, ModelPart[]? add, string? copyName)
        {
            var recipe = await scene.OnMainThread(() => ReadRecipe(mesh));
            var finishes = recipe.Materials.ToList();
            foreach (var patch in Items(materials ?? []))
            {
                var name = patch["name"]?.ToString() ?? throw new ArgumentException("Every material needs its name.");
                var index = finishes.FindIndex(m => m.Name == name);
                var changed = (ModelMaterial)McpJson.Patched(index < 0 ? new ModelMaterial() : finishes[index], typeof(ModelMaterial), patch);
                if (index < 0) finishes.Add(changed);
                else finishes[index] = changed;
            }
            var shapes = recipe.Parts.ToArray();
            foreach (var (number, fields) in parts ?? [])
            {
                if (!int.TryParse(number, out var i) || i < 0 || i >= shapes.Length) throw new ArgumentException($"There's no part {number}, they go from 0 to {shapes.Length - 1}.");
                shapes[i] = (ModelPart)McpJson.Patched(shapes[i], typeof(ModelPart), Items([fields]).First());
            }
            if (remove?.FirstOrDefault(i => i < 0 || i >= shapes.Length, -2) is { } none and not -2) throw new ArgumentException($"There's no part {none}, they go from 0 to {shapes.Length - 1}.");
            return await BuildModel(copyName ?? recipe.Name, [.. finishes], [.. shapes.Where((_, i) => remove?.Contains(i) != true), .. add ?? []], copyName is null ? mesh : null, recipe.TextureResolution, CancellationToken.None);
        }

        // ---- Scattering ----

        internal sealed class ScatterItem
        {
            [Description("Path of a mesh, or use 'prefab' or 'tree'")]
            public string? Mesh { get; set; }

            public string? Prefab { get; set; }

            [Description("A grown tree: Oak, Birch or Spruce")]
            public TreeKind? Tree { get; set; }

            [Description("Of a tree, from 0 to 1. Each differs a little.")]
            public float Age { get; set; } = LevelGrownTree.DefaultAge;

            [Description("How often it's picked compared to the others")]
            public float Weight { get; set; } = 1f;

            public float MinScale { get; set; } = 0.85f;
            public float MaxScale { get; set; } = 1.2f;

            [Description("Metres to sink it into the ground")]
            public float Sink { get; set; }

            [Description("Tilt it to the slope, for rocks and litter")]
            public bool AlignToSlope { get; set; }

            [Description("Degrees to lean at random")]
            public float Lean { get; set; }

            [Description("A collider, see describe(\"object\")")]
            public string? Collider { get; set; }
        }

        [McpServerTool, Description("Places many models at random over an area, the way nature or people would: rocks, bushes, flowers, litter, barrels. Keeps off roads, water, objects and steep slopes as asked. Tag them to delete or find them again later. Grass and forests are better painted with ground materials.")]
        public Task<string> scatter(ScatterItem[] items, Region region,
            [Description("How many. Or use 'density'.")] int? count = null,
            [Description("How many for each 100 square metres")] float? density = null,
            [Description("Metres between them at least")] float minSpacing = 1f,
            [Description("0..1: how much they gather in clumps")] float clumping = 0f,
            float maxSlopeDegrees = 35f,
            [Description("Metres to keep from paved roads and stamped paths, -1 to ignore them")] float roadClearance = 0.5f,
            [Description("Metres to keep from objects that are there, -1 to ignore them")] float objectClearance = 0.3f,
            bool avoidWater = true,
            [Description("Only on these ground materials")] string[]? onlyOn = null,
            [Description("Areas [[[x,z],...],...] to leave out")] float[][][]? except = null,
            string[]? tags = null, string? name = null, string? parentId = null, int seed = 1) => Do(() =>
        {
            if (items.Length == 0 || items.Any(i => (i.Mesh is null ? 0 : 1) + (i.Prefab is null ? 0 : 1) + (i.Tree is null ? 0 : 1) != 1)) throw new ArgumentException("Every item needs a mesh, a prefab or a tree.");
            // How far they reach at the bottom. Crowns of trees may hang over what's beside them.
            var widths = new Dictionary<ScatterItem, float>();
            foreach (var item in items)
                if (item.Mesh is not null && MeshOf(item.Mesh) is { } asset) widths[item] = MathF.Min(2f, (asset.BoundsMax - asset.BoundsMin).Xz.Length * 0.35f);
            var (min, max) = Checked(region);
            var random = new Random(seed);
            var world = scene._runtime.World;
            var allowed = onlyOn?.Select(m => MaterialNamed(m).Id).ToHashSet();
            var holes = (except ?? []).Select(p => p.Select(c => ToVector2(c, "except")).ToArray()).ToArray();
            Guid? parent = parentId is null ? null : (Find(parentId).Item as LevelObject)?.Id ?? throw new ArgumentException("'parentId' isn't an object.");

            // The size of the area, by trying places.
            var inside = 0;
            for (var i = 0; i < 4000; i++)
                if (random.NextSingle() < region.WeightAt(Anywhere())) inside++;
            var area = inside / 4000f * (max.X - min.X) * (max.Y - min.Y);
            var wanted = Math.Clamp(count ?? (int)MathF.Round((density ?? 1f) * area / 100f), 0, 5000);

            var obstacles = objectClearance < 0f ? [] : scene._runtime.Objects.Where(o => o.Asset is not null).Select(o =>
            {
                var (center, _) = SphereOf(o.Data);
                var half = (o.Asset!.BoundsMax - o.Asset.BoundsMin) * 0.5f * o.Data.Scale;
                return (At: center.Xz, Inverse: o.WorldMatrix.Inverted(), o.Asset.BoundsMin, o.Asset.BoundsMax, o.Data.Scale, Reach: half.Xz.Length + objectClearance + 3f);
            }).Concat(scene._runtime.Objects.Where(o => o.Asset is null && LevelGrownTree.TryRead(o.Data, out _)).Select(o =>
                // Only the trunks.
                (At: o.Data.Position.Xz, Inverse: Matrix4.CreateTranslation(-o.Data.Position), BoundsMin: new Vector3(-0.35f, 0f, -0.35f), BoundsMax: new Vector3(0.35f, 5f, 0.35f), Scale: Vector3.One, Reach: objectClearance + 4f)
            )).Where(o => o.At.X > min.X - o.Reach && o.At.X < max.X + o.Reach && o.At.Y > min.Y - o.Reach && o.At.Y < max.Y + o.Reach).ToArray();
            var paths = roadClearance < 0f ? [] : Level.Splines.Where(s => s.Points.Count > 1 && (s.Road is not null || s.Stamp is not null)).Select(s =>
                (Points: LevelSplineMath.SamplePolyline(s).Select(p => p.Position.Xz).ToArray(), Half: s.Width * 0.5f + SidewalkOf(s) + roadClearance)).ToArray();

            // What's near each square of 8 m, since a level can have tens of thousands of objects.
            var obstaclesAt = new Dictionary<(int, int), List<int>>();
            for (var i = 0; i < obstacles.Length; i++) AddNear(obstaclesAt, i, obstacles[i].At, obstacles[i].At, obstacles[i].Reach);
            var segments = paths.SelectMany(p => p.Points.Zip(p.Points.Skip(1), (a, b) => (A: a, B: b, p.Half))).ToArray();
            var segmentsAt = new Dictionary<(int, int), List<int>>();
            for (var i = 0; i < segments.Length; i++) AddNear(segmentsAt, i, segments[i].A, segments[i].B, segments[i].Half + widths.Values.DefaultIfEmpty().Max() * items.Max(m => m.MaxScale));

            var cell = MathF.Max(0.25f, minSpacing);
            var taken = new Dictionary<(int, int), List<Vector2>>();
            var total = items.Sum(i => MathF.Max(0f, i.Weight));
            var command = new EntitiesCommand(scene._runtime, $"Scatter {name ?? "models"}", Stale);
            var steps = new List<IUndoCommand> { command };
            var placed = 0;
            var refused = new Dictionary<string, int>();
            for (var tries = 0; placed < wanted && tries < wanted * 40 + 200; tries++)
            {
                var at = Anywhere();
                if (random.NextSingle() >= region.WeightAt(at)) continue;
                if (clumping > 0f && random.NextSingle() < clumping && Noise(at.X / 9f + seed * 3.7f, at.Y / 9f) < 0.55f) continue;
                var item = Picked();
                var scale = float.Lerp(item.MinScale, item.MaxScale, random.NextSingle());
                var own = widths.GetValueOrDefault(item) * scale;
                var problem = IsCrowded(at) ? "minSpacing" : holes.Any(h => Region.Contains(h, at)) ? "except"
                    : Near(segmentsAt, at).Exists(i => IsNear(segments[i].A, segments[i].B, segments[i].Half + own, at)) ? "roadClearance (roads, paths and rivers)"
                    : IsOnObject(at, own) ? "objectClearance" : null;
                var surface = problem is null ? scene._runtime.QuerySurface(at.X, at.Y) : default;
                problem ??= surface.Normal.Y < MathF.Cos(MathHelper.DegreesToRadians(maxSlopeDegrees)) ? "maxSlopeDegrees" : allowed is not null && !allowed.Contains(surface.MaterialId) ? "onlyOn"
                    : avoidWater && scene._runtime.QueryWater(at.X, at.Y).InWater ? "avoidWater" : null;
                if (problem is not null)
                {
                    refused[problem] = refused.GetValueOrDefault(problem) + 1;
                    continue;
                }

                var rotation = new Vector3((random.NextSingle() * 2f - 1f) * item.Lean, random.NextSingle() * 360f, (random.NextSingle() * 2f - 1f) * item.Lean);
                if (item.AlignToSlope) rotation = TransformMath.AlignUp(rotation, surface.Normal);
                var position = new Vector3(at.X, GroundAt(at.X, at.Y), at.Y);
                if (item.Tree is { } species)
                    command.Apply(EntityKind.Named("object"), null, GrownTree(species, position - new Vector3(0f, item.Sink * scale, 0f), rotation.Y, scale, item.Age + (random.NextSingle() - 0.5f) * 0.2f, false) with
                    {
                        Name = name ?? species.ToString(), ParentId = parent, Tags = tags ?? []
                    });
                else if (item.Prefab is not null)
                    steps.Add(new PrefabInstanceCommand(scene._runtime, scene._runtime.InstantiatePrefab(item.Prefab, position - new Vector3(0f, item.Sink, 0f), rotation, new Vector3(scale)), Stale));
                else
                {
                    var obj = OnGround(new LevelObject
                    {
                        Name = name ?? Path.GetFileNameWithoutExtension(item.Mesh!).Split('.')[0], Mesh = item.Mesh!, Position = position, Rotation = rotation, Scale = new Vector3(scale), ParentId = parent, Tags = tags ?? []
                    });
                    if (item.Collider is not null) obj = (LevelObject)McpJson.Patched(obj, typeof(LevelObject), new JsonObject { ["collider"] = item.Collider });
                    command.Apply(EntityKind.Named("object"), null, obj with { Position = obj.Position - new Vector3(0f, item.Sink * scale, 0f) });
                }
                if (!taken.TryGetValue(CellOf(at), out var there)) taken[CellOf(at)] = there = [];
                there.Add(at);
                placed++;
            }
            if (command.Count == 0) steps.Remove(command);
            return new { edit = Commit(command.Description, steps), placed, wanted, areaSquareMetres = MathF.Round(area), triesRefusedBy = placed < wanted ? refused : null };

            Vector2 Anywhere() => new(float.Lerp(min.X, max.X, random.NextSingle()), float.Lerp(min.Y, max.Y, random.NextSingle()));
            (int, int) CellOf(Vector2 at) => ((int)MathF.Floor(at.X / cell), (int)MathF.Floor(at.Y / cell));

            static (int, int) SquareOf(Vector2 at) => ((int)MathF.Floor(at.X / 8f), (int)MathF.Floor(at.Y / 8f));
            static List<int> Near(Dictionary<(int, int), List<int>> squares, Vector2 at) => squares.GetValueOrDefault(SquareOf(at)) ?? [];

            static void AddNear(Dictionary<(int, int), List<int>> squares, int index, Vector2 a, Vector2 b, float reach)
            {
                var (from, to) = (SquareOf(Vector2.ComponentMin(a, b) - new Vector2(reach)), SquareOf(Vector2.ComponentMax(a, b) + new Vector2(reach)));
                for (var x = from.Item1; x <= to.Item1; x++)
                for (var z = from.Item2; z <= to.Item2; z++)
                    if (squares.TryGetValue((x, z), out var there)) there.Add(index);
                    else squares[(x, z)] = [index];
            }

            bool IsCrowded(Vector2 at)
            {
                var (x, z) = CellOf(at);
                for (var i = x - 1; i <= x + 1; i++)
                for (var j = z - 1; j <= z + 1; j++)
                    if (taken.TryGetValue((i, j), out var there) && there.Any(t => (t - at).LengthSquared < minSpacing * minSpacing)) return true;
                return false;
            }

            ScatterItem Picked()
            {
                var pick = random.NextSingle() * total;
                foreach (var item in items)
                    if ((pick -= MathF.Max(0f, item.Weight)) <= 0f) return item;
                return items[^1];
            }

            bool IsOnObject(Vector2 at, float own)
            {
                var near = Near(obstaclesAt, at);
                if (near.Count == 0) return false;
                var ground = GroundAt(at.X, at.Y);
                return near.Exists(i => IsIn(obstacles[i], new Vector3(at.X, ground, at.Y), own));
            }

            // Within the box of the model, turned as it is.
            bool IsIn((Vector2 At, Matrix4 Inverse, Vector3 BoundsMin, Vector3 BoundsMax, Vector3 Scale, float Reach) o, Vector3 at, float own)
            {
                if ((o.At - at.Xz).LengthSquared > o.Reach * o.Reach) return false;
                var local = Vector3.TransformPosition(at, o.Inverse);
                var (padX, padZ) = ((objectClearance + own) / MathF.Max(1e-3f, MathF.Abs(o.Scale.X)), (objectClearance + own) / MathF.Max(1e-3f, MathF.Abs(o.Scale.Z)));
                return local.X > o.BoundsMin.X - padX && local.X < o.BoundsMax.X + padX && local.Z > o.BoundsMin.Z - padZ && local.Z < o.BoundsMax.Z + padZ;
            }
        });

        // ---- Shared ----

        private static float SidewalkOf(LevelSpline spline) => spline.Road is { } road ? MathF.Max(road.LeftSidewalk, road.RightSidewalk) : 0f;

        private static bool IsNear(Vector2 a, Vector2 b, float distance, Vector2 at)
        {
            var along = b - a;
            var t = along.LengthSquared < 1e-8f ? 0f : Math.Clamp(Vector2.Dot(at - a, along) / along.LengthSquared, 0f, 1f);
            return (at - a - along * t).LengthSquared < distance * distance;
        }

        private object Describe(string path, int uses)
        {
            try
            {
                using var stream = scene._runtime.OpenAsset(path);
                var mesh = CookedMesh.Read(stream);
                var submeshes = mesh.Lods.Length > 0 ? mesh.Submeshes.Skip((int)mesh.Lods[0].SubmeshOffset).Take((int)mesh.Lods[0].SubmeshCount) : mesh.Submeshes;
                return new { path, bounds = BoundsOf(path), triangles = submeshes.Sum(s => (long)s.IndexCount) / 3, uses };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                return new { path, error = ex.Message };
            }
        }

        private object? BoundsOf(string mesh) => MeshOf(mesh) is { } asset
            ? new { size = ToArray(asset.BoundsMax - asset.BoundsMin), min = ToArray(asset.BoundsMin), max = ToArray(asset.BoundsMax) } : null;

        private async Task<string[]> CookModels(IReadOnlyList<string> files, CancellationToken cancelled)
        {
            var meshes = new string[files.Count];
            for (var i = 0; i < files.Count; i++) meshes[i] = await Cooked(folder => SceneCooker.CookModel(files[i], folder), cancelled);
            await scene.OnMainThread(() =>
            {
                foreach (var mesh in meshes)
                {
                    scene._runtime.LoadMesh(mesh);
                    scene._picker.PrebuildAsync(scene._runtime, mesh);
                }
                Stale();
                return 0;
            });
            return meshes;
        }

        private async Task<(string Albedo, string Normal, string Orm, string Height)> CookMaps(TextureMaps maps, CancellationToken cancelled)
        {
            var paths = await Task.WhenAll(
                Cooked(folder => SceneCooker.CookTexture(maps.Albedo, folder), cancelled),
                maps.Normal is null ? Task.FromResult("") : Cooked(folder => SceneCooker.CookTexture(maps.Normal, folder, srgb: false, isNormalMap: true), cancelled),
                maps.Orm is null ? Task.FromResult("") : Cooked(folder => SceneCooker.CookTexture(maps.Orm, folder, srgb: false), cancelled),
                maps.Height is null ? Task.FromResult("") : Cooked(folder => SceneCooker.CookTexture(maps.Height, folder, srgb: false), cancelled));
            return (paths[0], paths[1], paths[2], paths[3]);
        }

        /// <summary>Cooks something into the level's assets off the main thread, and gives its path there.</summary>
        private async Task<string> Cooked(Func<string, string> cook, CancellationToken cancelled)
        {
            var root = await scene.OnMainThread(() => scene._objects.GetAssetsRoot(Level));
            await _cooking.WaitAsync(cancelled);
            string path;
            try
            {
                path = await Task.Run(() =>
                {
                    var folder = Path.Combine(root, LevelFile.AssetsDirName);
                    Directory.CreateDirectory(folder);
                    return Path.GetRelativePath(root, cook(folder)).Replace('\\', '/');
                }, cancelled);
            }
            finally
            {
                _cooking.Release();
            }
            // The level may have been saved to another folder meanwhile.
            await scene.OnMainThread(() =>
            {
                if (scene._objects.GetAssetsRoot(Level) is var now && now != root) ObjectManager.CopyAssets(root, now);
                return 0;
            });
            return path;
        }

        /// <summary>Keeps where free assets came from next to them.</summary>
        private Task RecordSource(string id, IEnumerable<string> paths) => scene.OnMainThread(() =>
        {
            var file = Path.Combine(scene._objects.GetAssetsRoot(Level), LevelFile.AssetsDirName, "cc0-sources.json");
            var sources = File.Exists(file) ? JsonSerializer.Deserialize<SortedDictionary<string, SortedSet<string>>>(File.ReadAllText(file))! : [];
            if (!sources.TryGetValue(id, out var known)) sources[id] = known = [];
            known.UnionWith(paths.Where(p => p.Length > 0));
            File.WriteAllText(file, JsonSerializer.Serialize(sources, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        });

        private static CallToolResult Sheet(Image?[] pictures, string text)
        {
            const int cell = 192;
            var columns = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(pictures.Length * 1.6f)), 1, 8);
            using var sheet = new Image<Rgba32>(columns * cell, (pictures.Length + columns - 1) / columns * cell, new Rgba32(48, 52, 58));
            for (var i = 0; i < pictures.Length; i++)
            {
                if (pictures[i] is not { } picture) continue;
                picture.Mutate(p => p.Resize(new ResizeOptions { Size = new Size(cell - 4, cell - 4), Mode = ResizeMode.Pad, PadColor = Color.FromPixel(new Rgba32(48, 52, 58)) }));
                var at = new Point(i % columns * cell + 2, i / columns * cell + 2);
                sheet.Mutate(s => s.DrawImage(picture, at, 1f));
                picture.Dispose();
            }
            using var file = new MemoryStream();
            sheet.SaveAsJpeg(file, new JpegEncoder { Quality = 85 });
            return new CallToolResult { Content = [ImageContentBlock.FromBytes(file.ToArray(), "image/jpeg"), new TextContentBlock { Text = $"{columns} pictures a row.\n{text}" }] };
        }
    }
}
