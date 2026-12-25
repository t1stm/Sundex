using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using BitOperations = System.Numerics.BitOperations;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        // What takes longer than clients wait goes on, and the same call later gets its result.
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _jobs = new();

        private async Task<string> InBackground(string tool, object arguments, Func<Task<string>> work, CancellationToken cancelled)
        {
            var key = $"{tool} {McpJson.Write(arguments)}";
            var job = _jobs.GetOrAdd(key, _ => new Lazy<Task<string>>(() => Task.Run(work))).Value;
            try
            {
                var result = await job.WaitAsync(ImportWait, cancelled);
                _jobs.TryRemove(key, out _);
                return result;
            }
            catch (TimeoutException) when (!job.IsCompleted)
            {
                return McpJson.Write(new { working = $"Not ready yet. Go on with something else and call {tool} again with exactly the same arguments for the result." });
            }
            catch when (job.IsCompleted)
            {
                _jobs.TryRemove(key, out _);
                throw;
            }
        }

        [McpServerTool, Description("Makes a model of a small plant with real leaves, for scatter, scatter_along_spline and create_entities: a bush, hedge, ivy for a wall, flowers, fern or reeds. Make 2 or 3 with another 'seed' so that they don't look alike. For trees use plant_trees, and for meadows ground materials.")]
        public Task<string> create_plant(string name, PlantShape plant, CancellationToken cancelled = default) => InBackground("create_plant", new { name, plant }, async () =>
        {
            var file = Path.Combine(EditorSession.DataFolder, "models", Guid.NewGuid().ToString("N")[..8], $"{Stem(name)}.gltf");
            var triangles = await Task.Run(() =>
            {
                var builder = new ModelBuilder(ModelBuilder.FinishesOf(plant, Path.GetDirectoryName(file)!));
                builder.AddPlant(plant);
                builder.Write(file);
                return builder.Triangles;
            });
            var mesh = (await CookModels([file], CancellationToken.None))[0];
            return await Do(() => new { mesh, triangles, bounds = BoundsOf(mesh) });
        }, cancelled);

        private static string Stem(string name) => new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

        [McpServerTool, Description("Plants single trees of the kinds that forests grow, which move in the wind and follow the seasons: in a square, a garden or along a street. They're objects with a sundex.grown_tree component, so move, scale and delete them as such. scatter plants many at random with 'tree' in its items. Whole forests are better painted with a ground material that grows trees. They aren't drawn from very far away.")]
        public Task<string> plant_trees(
            [Description("Oak, Birch or Spruce")] TreeKind species,
            [Description("[[x, z],...]")] float[][] at,
            [Description("How large compared to a usual one. An oak is about 15 m.")] float minScale = 0.85f, float maxScale = 1.15f,
            [Description("0 is young, 1 is old")] float age = LevelGrownTree.DefaultAge, bool dead = false,
            [Description("Metres around the trunk to keep free of the ground's own grass and trees")] float clearing = 0f,
            string[]? tags = null, string? name = null, int seed = 1) => Do(() =>
        {
            var random = new Random(seed);
            var command = new EntitiesCommand(scene._runtime, $"Plant {species}", Stale);
            var ids = new List<Guid>();
            foreach (var place in at)
            {
                var (x, z) = ToVector2(place, "at");
                var tree = GrownTree(species, new Vector3(x, GroundAt(x, z), z), random.NextSingle() * 360f, float.Lerp(minScale, maxScale, random.NextSingle()), age, dead) with
                {
                    Name = name ?? species.ToString(), Tags = tags ?? [], ClearVegetationPadding = clearing
                };
                command.Apply(EntityKind.Named("object"), null, tree);
                ids.Add(tree.Id);
            }
            return new { edit = Commit(command.Description, command.Count > 0 ? [command] : []), ids };
        });

        private static LevelObject GrownTree(TreeKind species, Vector3 position, float yaw, float scale, float age, bool dead) => new()
        {
            Position = position, Rotation = new Vector3(0f, yaw, 0f), Scale = new Vector3(scale),
            Components = [new LevelComponentData(LevelGrownTree.ComponentType, JsonSerializer.SerializeToElement(new { species = species.ToString(), age = Math.Clamp(age, 0f, 1f), dead }))]
        };

        [McpServerTool, Description("Makes textures of the level's models smaller to save memory, when validate_level says that they take too much. It can't be undone, and shows once the level is opened again. Leaves out those of the ground and roads unless they're named.")]
        public Task<string> limit_textures([Description("The most pixels a side may have: 256, 512, 1024 or 2048")] int size,
            [Description("Only textures with this in their path")] string? search = null, CancellationToken cancelled = default) => InBackground("limit_textures", new { size, search }, async () =>
        {
            if (size is < 64 or > 8192 || !BitOperations.IsPow2(size)) throw new ArgumentException("'size' is a power of two.");
            var (root, paths) = await scene.OnMainThread(() =>
            {
                var ground = Level.Materials.All.SelectMany(m => (string[])[m.AlbedoTexture, m.NormalTexture, m.OrmTexture, m.HeightTexture]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return (scene._objects.GetAssetsRoot(Level), scene._runtime.EnumerateAssets(".ktx2").FindAll(p => !p.StartsWith('$') && (search is null ? !ground.Contains(p) : p.Contains(search, StringComparison.OrdinalIgnoreCase))));
            });
            var (count, saved) = (0, 0L);
            Parallel.ForEach(paths, path =>
            {
                var file = Path.Combine(root, path);
                if (!File.Exists(file)) return;
                var before = new FileInfo(file).Length;
                Ktx2Image image;
                using (var stream = File.OpenRead(file)) image = Ktx2Image.Read(stream);
                if (Smaller(image, size) is not { } smaller) return;
                using (var stream = File.Create(file + ".part")) smaller.Write(stream);
                File.Move(file + ".part", file, overwrite: true);
                Interlocked.Increment(ref count);
                Interlocked.Add(ref saved, before - new FileInfo(file).Length);
            });
            return McpJson.Write(new { textures = count, savedMegabytes = saved >> 20, note = "Open the level again to use them." });
        }, cancelled);

        /// <summary>The image without its levels that are larger than <paramref name="size" />, or null when it has none of those.</summary>
        internal static Ktx2Image? Smaller(Ktx2Image image, int size)
        {
            var skip = 0;
            while (skip + 1 < image.MipLevels.Length && Math.Max(image.Width >> skip, image.Height >> skip) > size) skip++;
            return skip == 0 || image.Depth > 1 ? null : new Ktx2Image
            {
                Format = image.Format, Width = Math.Max(1, image.Width >> skip), Height = Math.Max(1, image.Height >> skip), LayerCount = image.LayerCount, FaceCount = image.FaceCount, MipLevels = image.MipLevels[skip..]
            };
        }
    }
}
