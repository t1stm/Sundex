using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Editor.Mcp;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        private const int MaxSamples = 4_200_000; // of 1 m, in one edit

        // ---- Ground ----

        [McpServerTool(ReadOnly = true), Description("Height, slope, ground material and water at places [[x,z],...].")]
        public Task<string> query_ground(float[][] points) => Do(() => points.Take(2000).Select(p =>
        {
            var at = ToVector2(p, "points");
            var surface = scene._runtime.QuerySurface(at.X, at.Y);
            var water = scene._runtime.QueryWater(at.X, at.Y);
            return new
            {
                at = p, height = MathF.Round(GroundAt(at.X, at.Y), 2),
                slopeDegrees = MathF.Round(MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(surface.Normal.Y, -1f, 1f))), 1),
                material = Level.Materials[surface.MaterialId]?.Name,
                water = water.InWater ? MathF.Round(water.SurfaceY, 2) : (float?)null,
                road = scene._runtime.World.Roads.Find(at.X, at.Y, out _, out _)?.Spline.Name
            };
        }).ToArray());

        [McpServerTool(ReadOnly = true), Description("Heights of an area as rows from north (minZ) to south, each from west to east, one number every 'step' metres.")]
        public Task<string> height_grid(float minX, float minZ, float maxX, float maxZ, float step = 16f) => Do(() =>
        {
            var (columns, rows) = ((int)((maxX - minX) / step) + 1, (int)((maxZ - minZ) / step) + 1);
            if (step < 0.5f || columns < 1 || rows < 1 || columns * rows > 6000) throw new ArgumentException("Ask for 6000 heights at most: use a larger step.");
            var heights = new float[rows][];
            for (var z = 0; z < rows; z++)
            {
                heights[z] = new float[columns];
                for (var x = 0; x < columns; x++) heights[z][x] = MathF.Round(GroundAt(minX + x * step, minZ + z * step), 1);
            }
            return new { minX, minZ, step, min = heights.Min(r => r.Min()), max = heights.Max(r => r.Max()), heights };
        });

        [McpServerTool, Description("Shapes the ground, any number of edits in order. Each has a region ('points' with 'radius', or 'polygon' or 'rectangle' with 'feather') and an action. Roads keep their height; painted paths and rivers move with the ground.")]
        public Task<string> sculpt(SculptEdit[] edits) => Do(() =>
        {
            var steps = new List<IUndoCommand>();
            foreach (var edit in edits)
            {
                var (min, max) = Checked(edit);
                Sculpt($"Sculpt {edit.Action}", min, max, steps, brush => Apply(brush, edit, min, max));
            }
            return new { edit = Commit(steps.Count == 1 ? steps[0].Description : "Sculpt terrain", steps) };
        });

        [McpServerTool, Description("Sets the ground from a grid of heights in metres: rows from north (minZ) to south, each from west to east, 'step' metres apart, smoothly interpolated. The way to lay out hills, valleys and level places all at once. Fades into the ground around over 'feather' metres inside the edge.")]
        public Task<string> set_height_grid(float minX, float minZ, float step, float[][] heights, float feather = 0f,
            [Description("Add to the ground that's there instead of replacing it")] bool relative = false) => Do(() =>
        {
            var (rows, columns) = (heights.Length, heights.Length == 0 ? 0 : heights[0].Length);
            if (rows < 2 || columns < 2 || heights.Any(r => r.Length != columns) || step < 1f) throw new ArgumentException("Give at least 2 rows of the same length, 1 m apart or more.");
            var min = new Vector2(minX, minZ);
            var max = min + new Vector2((columns - 1) * step, (rows - 1) * step);
            CheckSize(min, max);
            var steps = new List<IUndoCommand>();
            Sculpt("Set heights", min, max, steps, brush => EachSample(min, max, (x, z) =>
            {
                var target = HeightOf((x - minX) / step, (z - minZ) / step);
                var ground = brush.ReadWorldHeight(scene._runtime.World, Level, x, z);
                var edge = MathF.Min(MathF.Min(x - min.X, max.X - x), MathF.Min(z - min.Y, max.Y - z));
                var weight = feather <= 0f ? 1f : Smooth(edge / feather);
                brush.SetHeightSample(scene._runtime.World, Level, x, z, ground + (relative ? target : target - ground) * weight);
            }));
            return new { edit = Commit("Set heights", steps) };

            // Catmull-Rom both ways, so that slopes don't break at the grid's lines.
            float HeightOf(float u, float v)
            {
                var (i, j) = (Math.Clamp((int)u, 0, columns - 2), Math.Clamp((int)v, 0, rows - 2));
                Span<float> across = stackalloc float[4];
                for (var r = 0; r < 4; r++)
                {
                    var row = heights[Math.Clamp(j + r - 1, 0, rows - 1)];
                    across[r] = Cubic(row[Math.Max(i - 1, 0)], row[i], row[i + 1], row[Math.Min(i + 2, columns - 1)], u - i);
                }
                return Cubic(across[0], across[1], across[2], across[3], v - j);
            }

            static float Cubic(float a, float b, float c, float d, float t) =>
                b + 0.5f * t * (c - a + t * (2f * a - 5f * b + 4f * c - d + t * (3f * (b - c) + d - a)));
        });

        [McpServerTool, Description("Grades an even slope from one place to another, as [x, y, z] each, for ramps and terraces' access.")]
        public Task<string> ramp(float[] start, float[] end, float halfWidth = 4f, float strength = 1f, float hardness = 0.5f) => Do(() =>
            scene.ApplyRampWithSplines(ToVector3(start, "start"), ToVector3(end, "end"), halfWidth, strength, BrushFalloff.Smooth, hardness) is { } command
                ? new { edit = Commit("Sculpt ramp", [command]) } : throw new ArgumentException("The ramp changes nothing."));

        [McpServerTool, Description("Paints ground materials, any number of edits in order. Grass and trees grow by the material: paint 'Forest floor' for woods, 'Grass' for meadow, 'Dirt' for bare soil. Patches ('patchSize') make it look natural. It also covers squares and painted paths there: name them in 'except'. Gives for each edit how many square metres show the material now ('painted') and how many 'onlyOn' or 'except' left alone ('kept').")]
        public Task<string> paint(PaintEdit[] edits) => Do(() =>
        {
            var brush = new TerrainBrush();
            brush.BeginStroke("Paint ground", 0f);
            var materials = edits.Select(edit =>
            {
                Checked(edit);
                var material = MaterialNamed(edit.Material);
                return material.Paintable ? (material.Id, Ids(edit.OnlyOn), Ids(edit.Except)) : throw new ArgumentException($"'{material.Name}' can't be painted on the ground.");
            }).ToArray();
            var done = edits.Zip(materials, (edit, m) => Paint(brush, scene._runtime.World, Level, edit, m.Id, m.Item2, m.Item3)).Select(d => new { d.Painted, d.Kept }).ToArray();
            return new { edit = Commit("Paint ground", brush.EndStroke(Level) is { } command ? [command] : []), edits = done };

            byte[]? Ids(string[]? names) => names?.Select(m => MaterialNamed(m).Id).ToArray();
        });

        /// <summary>Paints one edit inside a stroke: how many samples show the material after it, and how many it had to leave as they are.</summary>
        internal static (int Painted, int Kept) Paint(TerrainBrush brush, World world, Level level, PaintEdit edit, byte material, byte[]? only, byte[]? except)
        {
            // What the edits before painted counts too.
            if (only is not null || except is not null) brush.FlushFrame(level);
            var (min, max) = edit.Bounds();
            var (painted, kept) = (0, 0);
            EachSample(min, max, (x, z) =>
            {
                var weight = edit.WeightAt(new Vector2(x, z)) * edit.Strength;
                if (weight <= 0.002f) return;
                if (only is not null || except is not null)
                {
                    var there = world.QuerySurface(x, z).MaterialId;
                    if (only?.Contains(there) == false || except?.Contains(there) == true)
                    {
                        kept++;
                        return;
                    }
                }
                if (edit.PatchSize > 0f)
                {
                    // The noise is mostly between 0.2 and 0.8.
                    var at = 0.8f - 0.6f * Math.Clamp(edit.PatchCoverage, 0f, 1f);
                    weight *= Smooth((Noise(x / edit.PatchSize, z / edit.PatchSize) - at) / 0.12f + 0.5f);
                }
                if (!brush.PaintSample(level, x, z, material, weight)) return;
                var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(brush.Read(level, x, z).Surface);
                if (cover >= 128 && (blendB >= 128 ? matB : matA) == material) painted++;
            });
            return (painted, kept);
        }

        [McpServerTool, Description("Paints by slope, altitude and curvature, such as rock on steep ground, around a place or over a whole level with fixed bounds. Rules apply in order: {material, minSlopeDeg, maxSlopeDeg, minAltitude, maxAltitude, minCurvature, maxCurvature, noiseScale, noiseThreshold, strength, feather}.")]
        public Task<string> auto_paint(Dictionary<string, JsonElement>[] rules, float[]? center = null, float radius = 0f) => Do(() =>
        {
            var parsed = Items(rules).Select(rule =>
            {
                var name = rule["material"]?.ToString() ?? throw new ArgumentException("A rule needs a 'material'.");
                rule.Remove("material");
                return (AutoPaintRule)McpJson.Patched(new AutoPaintRule(), typeof(AutoPaintRule), rule) with { MaterialId = MaterialNamed(name).Id };
            }).ToArray();
            var command = AutoPaint.ApplyRules(scene._runtime.World, Level, parsed, center is null ? null : ToVector2(center, "center"), radius);
            return new { edit = Commit("Auto-paint terrain", command is null ? [] : [command]) };
        });

        [McpServerTool, Description("Imports or exports the ground of a level with fixed bounds as a file: 'heightmap' (.png 16-bit, .raw, .r16, .r32, .exr) or 'splatmap' (RGBA .png, with a material for each channel).")]
        public Task<string> terrain_file(
            [Description("import or export")] string action, [Description("heightmap or splatmap")] string what, string path,
            float? minHeight = null, float? maxHeight = null,
            [Description("Splatmap: 4 materials for R, G, B and A")] string[]? materials = null) => Do(() =>
        {
            var world = scene._runtime.World;
            var ids = (materials ?? ["Grass", "Dirt", "Stone", "Forest floor"]).Select(m => MaterialNamed(m).Id).ToArray();
            if (ids.Length != 4) throw new ArgumentException("Give 4 materials.");
            ChunkEditCommand? command = null;
            switch (action, what)
            {
                case ("import", "heightmap"): command = HeightmapIO.ImportHeightmap(world, Level, path, minHeight, maxHeight); break;
                case ("import", "splatmap"): command = HeightmapIO.ImportSplatmap(Level, path, ids[0], ids[1], ids[2], ids[3]); break;
                case ("export", "heightmap"): HeightmapIO.ExportHeightmap(world, Level, path, minHeight, maxHeight); break;
                case ("export", "splatmap"): HeightmapIO.ExportSplatmap(Level, path, ids[0], ids[1], ids[2], ids[3]); break;
                default: throw new ArgumentException("'action' is import or export, 'what' heightmap or splatmap.");
            }
            return new { edit = Commit($"Import {what}", command is null ? [] : [command]), path };
        });

        [McpServerTool, Description("Sets how low and high the ground can go, the height trees end at and the height snow stays at.")]
        public Task<string> set_height_range(float? min = null, float? max = null, float? treeLine = null, float? snowLine = null) => Do(() =>
        {
            var before = LevelHeights.Of(Level);
            var after = new LevelHeights(new LevelHeightRange(min ?? before.Range.Min, max ?? before.Range.Max), treeLine ?? before.TreeLine, snowLine ?? before.SnowLine);
            if (after.Range.Max <= after.Range.Min + 1f) throw new ArgumentException("'max' has to be above 'min'.");
            after.ApplyTo(Level);
            return new { edit = Commit("Edit height range", [new HeightRangeEditCommand(Level, before, after, Stale)]), after };
        });

        [McpServerTool, Description("Fills the hollows around a place with natural lakes and carves the streams between them.")]
        public Task<string> generate_water(float[] center, float radius = 200f, [Description("0..1")] float wetness = 0.5f) => Do(() =>
        {
            var steps = new List<IUndoCommand>();
            var water = scene.AddGeneratedWater(ToVector2(center, "center"), Math.Clamp(radius, 50f, 1000f), wetness, steps);
            return new { edit = Commit("Generate water", steps), lakes = water.Lakes.Select(l => l.Id), streams = water.Streams.Count };
        });

        // ---- Ground materials ----

        [McpServerTool(ReadOnly = true), Description("The ground materials: built-in ones and the level's own, and which the trees' bark uses.")]
        public Task<string> list_materials(bool full = false) => Do(() => new
        {
            materials = Level.Materials.All.Select(m => full ? (object)m : new { m.Id, m.Name, m.Variant, m.Paintable, m.Grass, m.GrassHeight, m.Trees, m.TileMeters, textured = m.AlbedoTexture.Length > 0 }),
            treeBark = new { oak = Level.TreeBark[0], birch = Level.TreeBark[1], spruce = Level.TreeBark[2] }
        });

        [McpServerTool, Description("Adds a ground material, or changes one when 'material' names it. 'fields' are those of describe(\"material\"): variant Textured takes albedoTexture, normalTexture and ormTexture asset paths and tileMeters. 'grass' and 'trees' (0..1) grow vegetation on it, and 'grassHeight' is 1 for a meadow, about 0.15 for a mown lawn and up to 2. On textured ones, 'settings.normalIntensity' is the relief (0.043 as photographed, 0.085 twice that), and 'settings.warpStrength' 0 keeps the pattern of cobbles, bricks and tiles, which is shuffled against repetition otherwise. import_cc0 with as: \"ground\" makes textured ones for you.")]
        public Task<string> set_material(Dictionary<string, JsonElement> fields, string? material = null,
            [Description("The material a new one starts as a copy of")] string copyOf = "Grass") => Do(() =>
        {
            var before = material is null ? null : MaterialNamed(material);
            var from = before ?? MaterialNamed(copyOf);
            var patch = Items([fields])[0];
            patch.Remove("id");
            CheckAssets(patch);
            var after = (SurfaceMaterial)McpJson.Patched(from, typeof(SurfaceMaterial), patch);
            if (!SurfaceMaterial.IsValidVariant(after.Variant)) throw new ArgumentException($"There's no variant {after.Variant}.");
            return PutMaterial(before, after);
        });

        private object PutMaterial(SurfaceMaterial? before, SurfaceMaterial after)
        {
            if (before is null) after = Level.Materials.AddVariant(after, after.Name);
            var command = new MaterialEditCommand(Level, before, after, Stale);
            command.Redo();
            return new { edit = Commit(command.Description, [command]), id = after.Id, after.Name };
        }

        [McpServerTool, Description("Deletes one of the level's own ground materials. The ground it was on becomes Dirt.")]
        public Task<string> delete_material(string material) => Do(() =>
        {
            var doomed = MaterialNamed(material);
            if (doomed.Id < SurfaceMaterialTable.FirstCustomId) throw new ArgumentException("Built-in materials can't be deleted.");
            var steps = new List<IUndoCommand>();
            scene.RemoveMaterial(doomed, steps);
            return new { edit = Commit($"Delete material '{doomed.Name}'", steps) };
        });

        [McpServerTool, Description("Sets the bark material of the trees that grow on the ground: species oak, birch or spruce.")]
        public Task<string> set_tree_bark(string species, string material) => Do(() =>
        {
            var index = Array.IndexOf(["oak", "birch", "spruce"], species.ToLowerInvariant());
            var after = MaterialNamed(material);
            if (index < 0) throw new ArgumentException("'species' is oak, birch or spruce.");
            if (!after.IsBark) throw new ArgumentException($"'{after.Name}' isn't a bark. Add one with set_material, as a copy of a bark.");
            var before = Level.TreeBark[index];
            Level.SetTreeBark(index, after.Id);
            return new { edit = Commit("Change tree bark", [new TreeBarkEditCommand(Level, index, before, after.Id, Stale)]) };
        });

        // ---- Splines and roads ----

        [McpServerTool, Description("Creates a path through points and shapes the ground along it. A road with a 'road' preset is paved with a mesh, curbs, lanes and markings, and joins the roads it ends on or crosses into junctions. A trail is painted with 'material'. A river carves a bed, and 'water' fills it. Paths drawn later go over earlier ones. More fields in 'settings', see describe(\"spline\").")]
        public Task<string> create_spline(string name,
            [Description("[[x,z],...], or [[x,y,z],...] to set heights. Points 10 to 40 m apart give good curves.")] float[][] points,
            [Description("Road, Trail, River, Fence or Custom")] SplineKind kind = SplineKind.Road,
            [Description("Paving: street (sidewalks), country, track (gravel) or tram. Leave out for a path that's only painted.")] string? road = null,
            [Description("Metres. The preset's width if left out.")] float? width = null,
            [Description("Metres beside it over which the ground blends into it")] float? blendWidth = null,
            [Description("Ground material it's painted with, by name or id")] string? material = null,
            bool closed = false,
            [Description("Even out the heights along it, so that it doesn't follow every bump")] bool softenSlopes = true,
            [Description("Whether it shapes the ground. A path for a fence or a row of trees shouldn't.")] bool shapeGround = true,
            [Description("River: add the water")] bool water = false,
            Dictionary<string, JsonElement>? settings = null) => Do(() =>
        {
            if (points.Length < 2) throw new ArgumentException("A path needs at least 2 points.");
            var spline = new LevelSpline
            {
                Name = name, Kind = kind, Closed = closed, MaterialId = material is null ? SurfaceMaterialTable.BuiltInDirt : MaterialNamed(material).Id,
                Points = Array.ConvertAll(points, p => new LevelSplinePoint(p.Length == 3 ? new Vector3(p[0], p[1], p[2]) : new Vector3(p[0], GroundAt(p[0], p[1]), p[1])))
            };
            if (road is not null) spline = Paving(spline, road);
            if (settings is not null) spline = (LevelSpline)McpJson.Patched(spline, typeof(LevelSpline), Items([settings])[0]);
            if (settings?.ContainsKey("road") == true) spline = AsWideAsItsLanes(spline);
            if (softenSlopes && points.All(p => p.Length == 2)) spline = SplineTool.SoftenSlopes(spline);
            if (width is { } w) spline = spline with { Width = w };
            if (blendWidth is { } b) spline = spline with { BlendWidth = b };
            if (spline.Road is not null && !closed)
            {
                scene._runtime.World.Roads.Sync(Level);
                foreach (var atStart in (ReadOnlySpan<bool>)[true, false]) spline = RoadAlignment.Attach(scene._runtime.World.Roads, spline, atStart);
            }

            var steps = new List<IUndoCommand>();
            var plain = spline with { Road = null, Stamp = null };
            steps.Add(new SplineEditCommand(Level, null, plain, Level.Splines.Count, () => { }));
            Level.Splines.Add(plain);
            if (spline.Road is not null) scene.ChangeSpline(plain, spline, null, steps);
            else if (shapeGround)
            {
                var touched = new List<Guid>();
                SplineLayers.Change(Level, plain, plain, SplineStampPlace.Top, steps, touched);
                scene.FollowSplines(touched, steps);
            }
            Guid? waterId = null;
            if (water)
            {
                var body = new LevelWaterBody
                {
                    Name = $"{name} water", Kind = WaterBodyKind.River, SplineId = spline.Id, Elevation = -0.15f, Center = spline.Points[0].Position.Xz,
                    WaveScale = 0.55f, Clarity = 4.5f, FlowSpeed = 1.6f, FoamThreshold = 0.55f
                };
                var command = new EntitiesCommand(scene._runtime, "Add river water", Stale);
                command.Apply(EntityKind.Named("water_body"), null, body);
                steps.Add(command);
                waterId = body.Id;
            }
            var edit = Commit($"Add {kind} {name}", [AsSplineChange(spline.Id, $"Add {kind} {name}", steps)]);
            return new { edit, id = spline.Id, waterId, length = MathF.Round(LengthOf(spline), 1) };
        });

        [McpServerTool, Description("Paves a path as a road or changes the paving. 'preset': street, country, track, tram, or none to unpave. 'lanes': the name of a layout from list_lane_layouts. 'fields': any of describe(\"road\"), such as wear, leftSidewalk, yellowCentreLine, surface {texture, materialId}, stretches, bridges [{from, to, style: Modern|Stone|Wood}] with from and to in metres along it (Stone has arches, and both older styles suit streams in villages), or shoulder, the metres of grey gravel beside the lanes. 'details': things on it, as {kind: Crosswalk|Manhole|Drain|Pothole|Patch|Cracks|Stain, at: [x,z]} or {kind, along, side}, with optional size, depth, rotation, stretch.")]
        public Task<string> set_road(string splineId, string? preset = null, string? lanes = null,
            Dictionary<string, JsonElement>? fields = null, Dictionary<string, JsonElement>[]? details = null,
            [Description("Scatter potholes, cracks, patches and stains by the road's wear")] bool scatterWear = false) => Do(() =>
        {
            var before = SplineOf(splineId);
            var after = before;
            if (preset is not null) after = preset is "none" or "" ? after with { Road = null } : Paving(after, preset);
            if (after.Road is null && (lanes is not null || fields is not null || details is not null || scatterWear)) throw new ArgumentException("The path isn't paved. Give a preset too.");
            if (lanes is not null)
            {
                var layout = LaneTool.Layouts.FirstOrDefault(l => l.Name.Equals(lanes, StringComparison.OrdinalIgnoreCase));
                if (layout.Lanes is null) throw new ArgumentException($"Layouts: {string.Join("; ", LaneTool.Layouts.Select(l => l.Name))}.");
                after = LaneTool.WithLanes(after, [.. layout.Lanes]);
            }
            if (fields is not null) after = after with { Road = (RoadProfile)McpJson.Patched(after.Road!, typeof(RoadProfile), Items([fields])[0]) };
            if (fields?.ContainsKey("lanes") == true) after = AsWideAsItsLanes(after);
            if (scatterWear) after = after with { Road = RoadTool.Scatter(after) };
            if (details is not null)
            {
                var path = RoadPath.Create(after) ?? throw new ArgumentException("The road is too short.");
                var placed = new List<RoadDetail>(after.Road!.Details);
                foreach (var item in Items(details))
                {
                    if (!Enum.TryParse<RoadDetailKind>(item["kind"]?.ToString(), ignoreCase: true, out var kind)) throw new ArgumentException($"Kinds: {string.Join(", ", Enum.GetNames<RoadDetailKind>())}.");
                    var (along, side) = ((float?)item["along"] ?? 0f, (float?)item["side"] ?? 0f);
                    if (item["at"] is JsonArray { Count: 2 } at && !path.TryLocate(new Vector2((float)at[0]!, (float)at[1]!), out along, out side))
                        throw new ArgumentException($"{at.ToJsonString()} isn't on the road.");
                    item.Remove("at");
                    placed.Add((RoadDetail)McpJson.Patched(RoadDetail.Create(kind, along, side), typeof(RoadDetail), item) with { Id = Guid.NewGuid(), Along = along, Side = side });
                }
                after = after with { Road = after.Road with { Details = placed } };
            }
            var steps = new List<IUndoCommand>();
            EditSpline(before, after, steps);
            var now = SplineOf(splineId);
            return new { edit = Commit($"Pave {before.Name}", steps), now.Width, details = now.Road?.Details.Count, length = MathF.Round(LengthOf(now), 1) };
        });

        [McpServerTool(ReadOnly = true), Description("Places for buildings side by side along a path, facing it: [x, z, yaw] of the middle of each, for create_entities, and the lowest and highest ground under it. 'level' is a sculpt edit that levels it. Leaves out places on roads, in water and on objects.")]
        public Task<string> plots_along_spline(string splineId, float width, float depth,
            [Description("Left, Right or Both, seen along the path")] string side = "Both",
            [Description("Metres from the edge of the road and its sidewalk to the front")] float setback = 1f,
            [Description("Metres between neighbours")] float gap = 2f, float from = 0f, float? to = null) => Do(() =>
        {
            var spline = SplineOf(splineId);
            var path = RoadPath.Create(spline.Road is null ? spline with { Road = new RoadProfile { Shoulder = 0f } } : spline) ?? throw new ArgumentException("The path is too short.");
            if (width < 1f || depth < 1f || gap < 0f) throw new ArgumentException("Plots are at least 1 by 1 m.");
            var plots = new List<object>();
            foreach (var right in (ReadOnlySpan<bool>)[false, true])
            {
                if (side.Equals(right ? "Left" : "Right", StringComparison.OrdinalIgnoreCase)) continue;
                for (var along = from + width / 2f; along + width / 2f <= Math.Min(to ?? path.Length, path.Length) && plots.Count < 200; along += width + gap)
                {
                    var (position, direction) = path.At(along);
                    var outwards = new Vector2(-direction.Y, direction.X) * (right ? 1f : -1f);
                    var middle = position.Xz + outwards * (path.CoverAt(right, along) + setback + depth / 2f);
                    var yaw = MathHelper.RadiansToDegrees(MathF.Atan2(-outwards.X, -outwards.Y));
                    var plot = new Region { Rectangle = [middle.X, middle.Y, width, depth, yaw] };
                    var (low, high, isFree) = (float.MaxValue, float.MinValue, !Level.Objects.Exists(o => plot.WeightAt(o.Position.Xz) >= 1f));
                    for (var i = 0; i < 25 && isFree; i++)
                    {
                        var (u, v) = ((i % 5 - 2) / 4f * width, (i / 5 - 2) / 4f * depth);
                        var at = middle + direction * u + outwards * v;
                        var height = GroundAt(at.X, at.Y);
                        (low, high) = (MathF.Min(low, height), MathF.Max(high, height));
                        isFree = scene._runtime.World.Roads.Find(at.X, at.Y, out _, out _) is null && !scene._runtime.QueryWater(at.X, at.Y).InWater;
                    }
                    var (x, z, turn) = (MathF.Round(middle.X, 2), MathF.Round(middle.Y, 2), MathF.Round(yaw, 1));
                    if (isFree) plots.Add(new
                    {
                        at = new[] { x, z, turn }, low = MathF.Round(low, 2), high = MathF.Round(high, 2),
                        level = new { action = "SetHeight", rectangle = new[] { x, z, width + 1f, depth + 1f, turn }, height = MathF.Round((low + high) / 2f, 2), feather = 3f }
                    });
                }
            }
            return new { plots };
        });

        [McpServerTool(ReadOnly = true), Description("The lane layouts that set_road takes.")]
        public Task<string> list_lane_layouts() => Do(() => LaneTool.Layouts.Select(l => new { l.Name, l.Lanes }));

        [McpServerTool, Description("Does something with a path: 'smooth' curves it evenly through its points, 'soften_slopes' evens its heights out, 'to_ground' puts its points on the ground, 'stamp' has it shape the ground above the others, 'unstamp' gives the ground back, 'split' cuts it at point 'index'.")]
        public Task<string> edit_spline(string splineId, string action, int index = -1) => Do(() =>
        {
            var before = SplineOf(splineId);
            var steps = new List<IUndoCommand>();
            object? parts = null;
            switch (action)
            {
                case "smooth": EditSpline(before, SplineTool.SmoothCurve(before), steps); break;
                case "soften_slopes": EditSpline(before, SplineTool.SoftenSlopes(before), steps); break;
                case "to_ground":
                    EditSpline(before, before with
                    {
                        Points = [.. before.Points.Select(p => p with { Position = p.Position with { Y = scene._runtime.World.HeightWithoutSplines(p.Position.X, p.Position.Z) } })]
                    }, steps);
                    break;
                case "stamp" or "unstamp":
                    if (action == "unstamp" && before.Stamp is null) throw new ArgumentException("It isn't stamped.");
                    var touched = new List<Guid>();
                    var changes = new List<IUndoCommand>();
                    SplineLayers.Change(Level, before, before, action == "stamp" ? SplineStampPlace.Top : SplineStampPlace.Remove, changes, touched);
                    scene.FollowSplines(touched, changes);
                    steps.Add(AsSplineChange(before.Id, $"{action} {before.Name}", changes));
                    break;
                case "split":
                    if (LaneTool.Split(before, index) is not var (first, second)) throw new ArgumentException("'index' has to be a point between the ends.");
                    scene.PartRoad(before, first, second, null, steps);
                    parts = new[] { first.Id, second.Id };
                    break;
                default: throw new ArgumentException("'action' is smooth, soften_slopes, to_ground, stamp, unstamp or split.");
            }
            return new { edit = Commit($"{action} {before.Name}", steps), parts };
        });

        [McpServerTool, Description("Places a model or a prefab again and again along a path, such as lamp posts, fence panels or trees. They follow the path and the ground when those change. Doing it again with the same model on the same side replaces them; another model comes in addition.")]
        public Task<string> scatter_along_spline(string splineId, string? mesh = null, string? prefab = null, float spacing = 4f,
            [Description("[right of the path, up, forward] in metres")] float[]? offset = null,
            [Description("Turn them with the path: the model's +Z points forward along it, +X to its right")] bool align = true,
            [Description("Take away the other models that were placed along this side")] bool replaceOthers = false) => Do(() =>
        {
            var before = SplineOf(splineId);
            if (mesh is null == prefab is null) throw new ArgumentException("Give a mesh or a prefab.");
            if (mesh is not null) MeshOf(mesh);
            var spline = before with
            {
                ScatterMesh = mesh ?? before.ScatterMesh, ScatterSpacing = MathF.Max(0.2f, spacing),
                ScatterOffset = offset is null ? Vector3.Zero : ToVector3(offset, "offset"), ScatterAlignTangent = align
            };
            var steps = new List<IUndoCommand>();
            EditSpline(before, spline, steps);
            spline = SplineOf(splineId);
            if (replaceOthers)
            {
                bool IsHere(SplinePropLink? link) => link?.SplineId == spline.Id && MathF.Sign(link.Offset.X) == MathF.Sign(spline.ScatterOffset.X);
                var others = new PrefabChanges();
                foreach (var instance in Level.PrefabInstances)
                    if (IsHere(instance.SplineLink) && instance.PrefabPath != prefab) others.Add(instance, null);
                scene.ApplyPrefabs(others, steps);
                scene.ApplyProps([.. Level.Objects.Where(o => IsHere(o.SplineLink) && o.Mesh != mesh).Select(o => ((LevelObject?)o, (LevelObject?)null))], steps);
            }
            if (prefab is not null) scene.ApplyPrefabs(SplinePrefabs.Scatter(scene._runtime.World, spline, prefab, scene._runtime.LoadPrefab(prefab), Level), steps);
            else scene.ApplyProps(SplineTool.Scatter(scene._runtime.World, spline, mesh!, Level.Objects), steps);
            return new
            {
                edit = Commit($"Scatter along '{spline.Name}'", steps),
                placed = Level.Objects.Count(o => o.SplineLink?.SplineId == spline.Id && o.Mesh == mesh) + Level.PrefabInstances.Count(p => p.SplineLink?.SplineId == spline.Id && p.PrefabPath == prefab)
            };
        });

        [McpServerTool(ReadOnly = true), Description("The junctions of paved roads around a place, with the roads that meet there. 'lanes' adds the lanes that lead into and out of them, and where each leads, for set_junction.")]
        public Task<string> list_junctions(float[] near, float radius = 200f, bool lanes = false) => Do(() => JunctionsNear(ToVector2(near, "near"), radius).Select(j => new
        {
            j.Position, radius = MathF.Round(j.Radius, 1), settings = j.Settings,
            arms = j.Arms.Select(a => new
            {
                road = a.SplineId, name = Level.FindSpline(a.SplineId)?.Name, along = MathF.Round(a.Along, 1), a.At, comesFrom = LaneTool.DirectionOf(a), a.Yields,
                @in = lanes ? a.In.Select(p => p.Ref) : null, @out = lanes ? a.Out.Select(p => p.Ref) : null
            }),
            ways = !lanes ? null : j.Connections.Select(c => new { from = c.From.Ref, to = c.To.Ref, c.Turn })
        }));

        [McpServerTool, Description("Sets who goes first at the junction nearest to a place, and its lines and turns: fields of describe(\"junction\"), such as control (Auto, None, Yield, Stop, Signals), stopLines, arrows, guideLines, bans and routes with lanes from list_junctions. 'crosswalks' adds one on every road that leads there.")]
        public Task<string> set_junction(float[] near, Dictionary<string, JsonElement>? fields = null, bool crosswalks = false) => Do(() =>
        {
            var at = ToVector2(near, "near");
            var junction = JunctionsNear(at, 60f).MinBy(j => (j.Position - at).LengthSquared) ?? throw new ArgumentException("There's no junction within 60 m.");
            var steps = new List<IUndoCommand>();
            var settings = LaneTool.SettingsOf(junction);
            var after = fields is null ? settings : (LevelJunction)McpJson.Patched(settings, typeof(LevelJunction), Items([fields])[0]) with { Id = settings.Id, Position = settings.Position };
            if (!ReferenceEquals(after, settings))
            {
                var command = new JunctionEditCommand(Level, junction.Settings, after.IsPlain ? null : after, Stale);
                command.Redo();
                steps.Add(command);
            }
            if (crosswalks)
                foreach (var arm in junction.Arms)
                    if (Level.FindSpline(arm.SplineId) is { Road: { } road } spline && LaneTool.CrosswalkOf(arm, road) is null && LaneTool.NewCrosswalk(arm) is { } crosswalk)
                        EditSpline(spline, spline with { Road = road with { Details = [.. road.Details, crosswalk] } }, steps);
            return new { edit = Commit("Edit junction", steps), junction.Position };
        });

        // ---- Shared ----

        private List<RoadJunction> JunctionsNear(Vector2 at, float radius)
        {
            var found = new List<RoadJunction>();
            scene._runtime.World.Roads.Sync(Level);
            scene._runtime.World.Roads.JunctionsNear(at, radius, found);
            return found;
        }

        private LevelSpline SplineOf(string id) =>
            Guid.TryParse(id, out var guid) && Level.FindSpline(guid) is { } spline ? spline : throw new ArgumentException($"There's no spline {id}.");

        private static LevelSpline Paving(LevelSpline spline, string preset) => preset.ToLowerInvariant() is "street" or "country" or "track" or "tram"
            ? Paved(spline, preset.ToLowerInvariant()) : throw new ArgumentException("'preset' is street, country, track or tram.");

        private static LevelSpline AsWideAsItsLanes(LevelSpline spline) =>
            spline.Road is { Lanes.Count: > 0 } road ? spline with { Width = RoadLanes.WidthOf([.. road.Lanes]) } : spline;

        // The ground, props, water and junctions follow.
        private void EditSpline(LevelSpline before, LevelSpline after, List<IUndoCommand> steps)
        {
            if (before == after) return;
            var changes = new List<IUndoCommand>();
            if (!scene.ChangeSpline(before, after, null, changes)) return;
            scene.NotifyRiverMoved(before.Id);
            steps.Add(AsSplineChange(before.Id, $"Edit spline {before.Name}", changes));
        }

        private SplineChangeCommand AsSplineChange(Guid id, string description, List<IUndoCommand> steps) => new(id, description, steps, () =>
        {
            scene.NotifyRiverMoved(id);
            Stale();
        });

        private static float LengthOf(LevelSpline spline) => LevelSplineMath.SamplePolyline(spline) is { Count: > 0 } samples ? samples[^1].Distance : 0f;

        private SurfaceMaterial MaterialNamed(string name) =>
            Level.Materials.All.FirstOrDefault(m => m.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (byte.TryParse(name, out var id) ? Level.Materials[id] : null)
            ?? throw new ArgumentException($"There's no ground material '{name}'. Materials: {string.Join(", ", Level.Materials.All.Select(m => m.Name))}.");

        private static (Vector2 Min, Vector2 Max) Checked(Region region)
        {
            var (min, max) = region.Bounds();
            CheckSize(min, max);
            return (min, max);
        }

        private static void CheckSize(Vector2 min, Vector2 max)
        {
            if ((max.X - min.X) * (max.Y - min.Y) > MaxSamples) throw new ArgumentException("That's too large for one edit: 2 by 2 km at most.");
        }

        private static void EachSample(Vector2 min, Vector2 max, Action<int, int> visit)
        {
            for (var z = (int)MathF.Ceiling(min.Y); z <= (int)MathF.Floor(max.Y); z++)
            for (var x = (int)MathF.Ceiling(min.X); x <= (int)MathF.Floor(max.X); x++)
                visit(x, z);
        }

        /// <summary>Changes the ground under the splines with a brush of its own, so that a stroke of the user isn't disturbed.</summary>
        private void Sculpt(string description, Vector2 min, Vector2 max, List<IUndoCommand> steps, Action<TerrainBrush> change)
        {
            var brush = new TerrainBrush();
            brush.BeginStroke(description, 0f);
            var originals = new Dictionary<Guid, LevelSpline>();
            var touched = SplineLayers.SculptUnderStamps(brush, scene._runtime.World, Level, min, max, () => change(brush), originals);
            var hitLimit = brush.HitChunkLimit;
            if (brush.EndStroke(Level) is { } chunks) steps.Add(chunks);
            foreach (var (id, before) in originals)
            {
                var at = Level.Splines.FindIndex(s => s.Id == id);
                if (at < 0 || Level.Splines[at] == before) continue;
                steps.Add(new SplineEditCommand(Level, before, Level.Splines[at], at, Stale));
                scene.NotifyRiverMoved(id);
            }
            if (touched.Count > 0) scene.FollowSplines(touched, steps);
            if (hitLimit) throw new InvalidOperationException("The level has as many edited chunks as it can hold.");
        }

        private void Apply(TerrainBrush brush, SculptEdit edit, Vector2 min, Vector2 max)
        {
            var world = scene._runtime.World;
            switch (edit.Action)
            {
                case SculptAction.Raise or SculptAction.Lower or SculptAction.SetHeight or SculptAction.Noise:
                    var target = edit.Height ?? brush.ReadWorldHeight(world, Level, edit.First.X, edit.First.Y);
                    EachSample(min, max, (x, z) =>
                    {
                        var weight = edit.WeightAt(new Vector2(x, z));
                        if (weight <= 0f) return;
                        var ground = brush.ReadWorldHeight(world, Level, x, z);
                        brush.SetHeightSample(world, Level, x, z, edit.Action switch
                        {
                            SculptAction.Raise => ground + edit.Amount * weight,
                            SculptAction.Lower => ground - edit.Amount * weight,
                            SculptAction.SetHeight => float.Lerp(ground, target, weight * Math.Clamp(edit.Amount, 0f, 1f)),
                            _ => ground + edit.Amount * weight * Bumps(x, z)
                        });
                    });
                    break;
                case SculptAction.Smooth:
                    SmoothOut(brush, edit, min, max);
                    break;
                default:
                    var options = new BrushOptions
                    {
                        Falloff = edit.Falloff, Hardness = edit.Hardness, TerraceStep = edit.TerraceStep, StampRotationDeg = edit.StampRotation,
                        Stamp = edit.Action != SculptAction.Stamp ? null : File.Exists(edit.Stamp) ? AlphaStamp.Load(edit.Stamp) : AlphaStamp.CreatePreset(edit.Stamp),
                        StampInvert = edit.Amount < 0f
                    };
                    var mode = Enum.Parse<SculptMode>(edit.Action.ToString());
                    if (mode == SculptMode.Stamp)
                    {
                        // One dab moves the ground by 0.6 m times the strength at most.
                        foreach (var at in edit.Line) brush.ApplySculpt(world, Level, at, edit.Radius, MathF.Abs(edit.Amount) / 0.6f, mode, 0.05f, options);
                        break;
                    }
                    var passes = mode == SculptMode.Reset ? 40 : Math.Clamp(edit.Passes, 1, 60);
                    foreach (var dab in Dabs(edit, min, max))
                        for (var pass = 0; pass < passes; pass++)
                            brush.ApplySculpt(world, Level, dab.At, dab.Radius, MathF.Max(0.01f, MathF.Abs(edit.Amount)), mode, 0.05f, options);
                    break;
            }

            float Bumps(int x, int z)
            {
                var (sum, size, high) = (0f, MathF.Max(1f, edit.NoiseSize), 0.55f);
                for (var octave = 0; octave < 4; octave++, size *= 0.5f, high *= 0.5f)
                {
                    var n = Noise(x / size + octave * 17.3f, z / size - octave * 9.1f) * 2f - 1f;
                    sum += high * (edit.NoiseRidged ? 1f - 2f * MathF.Abs(n) : n);
                }
                return sum;
            }
        }

        // Where a round brush has to be put down to cover the region.
        private static IEnumerable<(Vector2 At, float Radius)> Dabs(Region region, Vector2 min, Vector2 max)
        {
            if (region.Polygon is not null)
            {
                var radius = Math.Clamp(MathF.Min(max.X - min.X, max.Y - min.Y) * 0.25f, 3f, 24f);
                for (var z = min.Y; z <= max.Y; z += radius)
                for (var x = min.X; x <= max.X; x += radius)
                    if (region.WeightAt(new Vector2(x, z)) > 0.5f) yield return (new Vector2(x, z), radius);
                yield break;
            }
            yield return (region.First, region.Radius);
            for (var i = 0; i + 1 < region.Line.Count; i++)
            {
                var along = region.Line[i + 1] - region.Line[i];
                var count = (int)MathF.Ceiling(along.Length / MathF.Max(1f, region.Radius * 0.5f));
                for (var n = 1; n <= count; n++) yield return (region.Line[i] + along * ((float)n / count), region.Radius);
            }
        }

        private void SmoothOut(TerrainBrush brush, SculptEdit edit, Vector2 min, Vector2 max)
        {
            var world = scene._runtime.World;
            var (x0, z0) = ((int)MathF.Floor(min.X) - 1, (int)MathF.Floor(min.Y) - 1);
            var (width, depth) = ((int)MathF.Ceiling(max.X) + 2 - x0, (int)MathF.Ceiling(max.Y) + 2 - z0);
            var heights = new float[width, depth];
            var weights = new float[width, depth];
            for (var z = 0; z < depth; z++)
            for (var x = 0; x < width; x++)
            {
                heights[x, z] = brush.ReadWorldHeight(world, Level, x0 + x, z0 + z);
                weights[x, z] = edit.WeightAt(new Vector2(x0 + x, z0 + z)) * Math.Clamp(edit.Amount, 0f, 1f);
            }
            var next = (float[,])heights.Clone();
            for (var pass = 0; pass < Math.Clamp(edit.Passes, 1, 60); pass++)
            {
                for (var z = 1; z < depth - 1; z++)
                for (var x = 1; x < width - 1; x++)
                {
                    var around = (heights[x - 1, z] + heights[x + 1, z] + heights[x, z - 1] + heights[x, z + 1]) * 0.25f;
                    next[x, z] = float.Lerp(heights[x, z], around, weights[x, z]);
                }
                (heights, next) = (next, heights);
            }
            for (var z = 1; z < depth - 1; z++)
            for (var x = 1; x < width - 1; x++)
                if (weights[x, z] > 0f) brush.SetHeightSample(world, Level, x0 + x, z0 + z, heights[x, z]);
        }

        private static float Smooth(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        // Value noise, 0 to 1.
        private static float Noise(float x, float z)
        {
            var (ix, iz) = ((int)MathF.Floor(x), (int)MathF.Floor(z));
            var (u, v) = (Smooth(x - ix), Smooth(z - iz));
            return float.Lerp(float.Lerp(Hash(ix, iz), Hash(ix + 1, iz), u), float.Lerp(Hash(ix, iz + 1), Hash(ix + 1, iz + 1), u), v);

            static float Hash(int a, int b)
            {
                var h = (uint)a * 374761393u + (uint)b * 668265263u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xffffff) / 16777215f;
            }
        }
    }
}
