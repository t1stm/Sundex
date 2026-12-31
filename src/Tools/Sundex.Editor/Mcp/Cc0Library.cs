using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Image = SixLabors.ImageSharp.Image;
using ImageExtensions = SixLabors.ImageSharp.ImageExtensions;

namespace Sundex.Editor.Mcp;

/// <summary>A free asset: <see cref="Id" /> is its source and its name there, such as <c>polyhaven:boulder_01</c>.</summary>
internal sealed record Cc0Asset(string Id, string Kind, string Name, IReadOnlyList<string> Tags, float[]? SizeMetres, long? Triangles, string Preview)
{
    public int Popularity { get; init; }

    /// <summary>How long a sound is.</summary>
    public float? Seconds { get; init; }
}

/// <summary>
///     The image files of a texture. <see cref="Orm" /> has occlusion, roughness and metalness in its channels, and
///     <see cref="Height" /> its relief, from black to white <see cref="HeightDepth" /> metres higher.
/// </summary>
internal sealed record TextureMaps(string Albedo, string? Normal, string? Orm, float TileMetres, string? Height = null, float HeightDepth = 0f);

/// <summary>Finds and downloads CC0 models and textures from Poly Haven and ambientCG and sounds from Openverse, and keeps them in a folder to use again.</summary>
internal sealed partial class Cc0Library(string folder) : IDisposable
{
    private const string PolyHaven = "polyhaven";
    private const string AmbientCg = "ambientcg";
    private const string Openverse = "openverse";
    private const long MaxDownload = 400L * 1024 * 1024;

    // Openverse lets anonymous users search 10 times a day, so what it answered is kept. An account's key, which it gives
    // for free, allows more.
    private static readonly TimeSpan OpenverseKept = TimeSpan.FromDays(30);
    private const string OpenverseApi = "https://api.openverse.org/v1/";
    private const string OpenverseIdVariable = "OPENVERSE_CLIENT_ID";
    private const string OpenverseSecretVariable = "OPENVERSE_CLIENT_SECRET";
    private readonly SemaphoreSlim _signingIn = new(1);
    private (string Token, DateTime Until) _openverseToken;

    private static readonly string[] Hosts = ["api.polyhaven.com", "dl.polyhaven.org", "cdn.polyhaven.com", "ambientcg.com", "acg-media.struffelproductions.com", "acg-download.struffelproductions.com",
        "api.openverse.org", "cdn.freesound.org", "upload.wikimedia.org"];

    private readonly HttpClient _http = CreateClient();
    private readonly SemaphoreSlim _downloads = new(6);
    private readonly ConcurrentDictionary<string, Lazy<Task<JsonObject>>> _json = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _busy = new();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Sundex-Development/0.1");
        return http;
    }

    public void Dispose()
    {
        _http.Dispose();
        _signingIn.Dispose();
    }

    /// <summary>Those whose name, tags or categories have all the words of a query, most downloaded first.</summary>
    public async Task<List<Cc0Asset>> SearchAsync(string kind, string query, CancellationToken cancelled)
    {
        if (kind is not ("model" or "texture" or "decal" or "sound")) throw new ArgumentException("'kind' is model, texture, decal or sound.");
        var words = query.ToLowerInvariant().Split([' ', ',', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        var found = new List<Cc0Asset>();
        if (kind == "sound")
        {
            if (words.Length == 0) throw new ArgumentException("Sounds need a query.");
            // The formats that the engine plays. It gives anonymous users no more than 20 at once.
            var listing = await JsonAt($"https://api.openverse.org/v1/audio/?q={Uri.EscapeDataString(string.Join(' ', words))}&license=cc0&extension=mp3,wav,flac&page_size=20").WaitAsync(cancelled);
            foreach (var node in listing["results"] as JsonArray ?? [])
                found.Add(new Cc0Asset($"{Openverse}:{node!["id"]}", kind, node["title"]?.ToString() ?? "", [.. (node["tags"] as JsonArray ?? []).Select(t => t!["name"]!.ToString())], null, null, "")
                {
                    Seconds = (float?)node["duration"] is { } length ? MathF.Round(length / 1000f, 1) : null
                });
            return found;
        }
        if (kind != "decal")
        {
            var listing = await JsonAt($"https://api.polyhaven.com/assets?t={kind}s").WaitAsync(cancelled);
            foreach (var (id, node) in listing)
            {
                var asset = node!.AsObject();
                var text = $"{id} {asset["name"]} {Joined(asset["tags"])} {Joined(asset["categories"])}".ToLowerInvariant();
                if (!words.All(text.Contains)) continue;
                found.Add(new Cc0Asset($"{PolyHaven}:{id}", kind, asset["name"]?.ToString() ?? id, Strings(asset["tags"]),
                    (asset["dimensions"] as JsonArray)?.Select(d => MathF.Round((float)d! / 1000f, 2)).ToArray(), (long?)asset["polycount"],
                    $"https://cdn.polyhaven.com/asset_img/thumbs/{Uri.EscapeDataString(id)}.png?height=256") { Popularity = (int?)asset["download_count"] ?? 0 });
            }
        }
        if (kind != "model")
        {
            var type = kind == "decal" ? "Decal" : "Material";
            var listing = await JsonAt($"https://ambientcg.com/api/v2/full_json?type={type}&q={Uri.EscapeDataString(string.Join(' ', words))}&limit=60&include=downloadData,imageData,tagData,dimensionsData,displayData").WaitAsync(cancelled);
            foreach (var node in listing["foundAssets"] as JsonArray ?? [])
            {
                var asset = node!.AsObject();
                var id = asset["assetId"]!.ToString();
                var size = (float?)asset["dimensionX"] is > 0f and var x ? new[] { x / 100f, ((float?)asset["dimensionY"] ?? x) / 100f } : null;
                found.Add(new Cc0Asset($"{AmbientCg}:{id}", kind, asset["displayName"]?.ToString() ?? id, Strings(asset["tags"]), size, null,
                    asset["previewImage"]?["256-JPG-FFFFFF"]?.ToString() ?? asset["previewImage"]?["256-PNG"]?.ToString() ?? "") { Popularity = (int?)asset["downloadCount"] ?? 0 });
            }
        }
        found.Sort((a, b) => b.Popularity.CompareTo(a.Popularity));
        return found;

        static string Joined(JsonNode? list) => string.Join(' ', Strings(list));
    }

    public async Task<byte[]?> PreviewAsync(Cc0Asset asset, CancellationToken cancelled)
    {
        try
        {
            return asset.Preview.Length == 0 ? null : await BytesAt(asset.Preview, cancelled);
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>Downloads a model with its textures and gives the path of its glTF file.</summary>
    public async Task<string> ModelAsync(string id, string resolution, CancellationToken cancelled)
    {
        var (source, name) = Parse(id);
        if (source != PolyHaven) throw new ArgumentException("Models come from Poly Haven: polyhaven:<name>.");
        var files = await JsonAt($"https://api.polyhaven.com/files/{name}").WaitAsync(cancelled);
        if (files["gltf"]?[resolution]?["gltf"] is not JsonObject gltf)
            throw new ArgumentException($"'{id}' has no {resolution} model. Resolutions: {string.Join(", ", (files["gltf"] as JsonObject)?.Select(r => r.Key) ?? [])}.");

        var into = Path.Combine(folder, PolyHaven, name, resolution);
        var main = Path.Combine(into, $"{name}.gltf");
        await Once(main, async () =>
        {
            var parts = gltf["include"] as JsonObject ?? [];
            await Task.WhenAll(parts.Select(part => DownloadTo(part.Value!["url"]!.ToString(), Inside(into, part.Key), cancelled)));
            await DownloadTo(gltf["url"]!.ToString(), main, cancelled);
        }, cancelled);
        return main;
    }

    /// <summary>Downloads a sound and gives the path of its file.</summary>
    public async Task<string> SoundAsync(string id, CancellationToken cancelled)
    {
        var (source, name) = Parse(id);
        if (source != Openverse) throw new ArgumentException("Sounds come from Openverse: openverse:<id>.");
        var sound = await JsonAt($"https://api.openverse.org/v1/audio/{name}/").WaitAsync(cancelled);
        if (sound["license"]?.ToString() != "cc0") throw new ArgumentException($"'{id}' isn't CC0.");
        var url = sound["url"]!.ToString();
        var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
        if (extension is not (".mp3" or ".wav" or ".flac")) throw new ArgumentException($"The engine doesn't play {extension} files.");
        var title = Safe(sound["title"]?.ToString() ?? "sound");
        var file = Path.Combine(folder, Openverse, $"{title[..Math.Min(40, title.Length)]}_{name[..Math.Min(8, name.Length)]}{extension}");
        await Once(file, () => DownloadTo(url, file, cancelled), cancelled);
        return file;
    }

    /// <summary>Downloads the maps of a texture, with occlusion, roughness and metalness put into one image.</summary>
    public async Task<TextureMaps> TextureAsync(string id, string resolution, CancellationToken cancelled)
    {
        var (source, name) = Parse(id);
        var into = Path.Combine(folder, source, name, resolution);
        string[] saved = [Path.Combine(into, $"{name}_albedo.png"), Path.Combine(into, $"{name}_normal.png"), Path.Combine(into, $"{name}_orm.png")];
        var (heightFile, depthFile) = (Path.Combine(into, $"{name}_height.png"), Path.Combine(into, $"{name}_depth.txt"));
        var tile = 2f;
        if (source == PolyHaven)
        {
            var listing = await JsonAt("https://api.polyhaven.com/assets?t=textures").WaitAsync(cancelled);
            if (listing[name] is not JsonObject asset) throw new ArgumentException($"There's no texture '{id}'. Find one with search_cc0.");
            if (asset["dimensions"] is JsonArray { Count: > 0 } size) tile = (float)size[0]! / 1000f;
            saved = Array.ConvertAll(saved, path => Path.ChangeExtension(path, ".jpg"));
            await Once(saved[0], async () =>
            {
                var files = await JsonAt($"https://api.polyhaven.com/files/{name}").WaitAsync(cancelled);
                string? Url(string map) => files[map]?[resolution]?["jpg"]?["url"]?.ToString();
                if (Url("nor_gl") is { } normal) await DownloadTo(normal, saved[1], cancelled);
                if (Url("arm") is { } arm) await DownloadTo(arm, saved[2], cancelled);
                await DownloadTo(Url("Diffuse") ?? throw new ArgumentException($"'{id}' has no {resolution} image."), saved[0], cancelled);
            }, cancelled);
            await Once(depthFile, async () =>
            {
                var files = await JsonAt($"https://api.polyhaven.com/files/{name}").WaitAsync(cancelled);
                var image = files["Displacement"]?[resolution]?["jpg"]?["url"]?.ToString() is { } url ? await BytesAt(url, cancelled) : null;
                await Task.Run(() => WriteHeight(image is null ? null : Image.Load<Rgba32>(image), saved[1], heightFile, depthFile), cancelled);
            }, cancelled);
        }
        else
        {
            var listing = await JsonAt($"https://ambientcg.com/api/v2/full_json?id={name}&include=downloadData,dimensionsData").WaitAsync(cancelled);
            if ((listing["foundAssets"] as JsonArray)?.FirstOrDefault(a => a!["assetId"]!.ToString() == name) is not JsonObject asset)
                throw new ArgumentException($"There's no texture '{id}'. Find one with search_cc0.");
            if ((float?)asset["dimensionX"] is > 0f and var width) tile = width / 100f;
            await Once(saved[0], async () => await Task.Run(async () => Unpack(await Archive(), saved), cancelled), cancelled);
            await Once(depthFile, async () => await Task.Run(async () =>
            {
                using var zip = await Archive();
                WriteHeight(Map(zip, "_Displacement"), saved[1], heightFile, depthFile);
            }, cancelled), cancelled);

            async Task<ZipArchive> Archive()
            {
                var downloads = asset["downloadFolders"]?["default"]?["downloadFiletypeCategories"]?["zip"]?["downloads"] as JsonArray ?? [];
                var wanted = $"{resolution.ToUpperInvariant()}-JPG";
                var link = downloads.FirstOrDefault(d => d!["attribute"]?.ToString() == wanted)?["downloadLink"]?.ToString()
                           ?? throw new ArgumentException($"'{id}' has no {resolution}. It has {string.Join(", ", downloads.Select(d => d!["attribute"]))}.");
                return new ZipArchive(new MemoryStream(await BytesAt(link, cancelled)));
            }
        }
        tile = Math.Clamp(tile, 0.1f, 60f);
        var depth = MathF.Min(tile * float.Parse(await File.ReadAllTextAsync(depthFile, cancelled), CultureInfo.InvariantCulture), MaxRelief);
        return new TextureMaps(saved[0], File.Exists(saved[1]) ? saved[1] : null, File.Exists(saved[2]) ? saved[2] : null, tile,
            depth >= MinRelief ? heightFile : null, depth);
    }

    // What a texture's relief is worth showing from, and what it's kept to, in metres.
    private const float MinRelief = 0.002f;
    private const float MaxRelief = 0.08f;

    // Saves a height map with its whole range used, and how deep that is in widths of the texture, which none of the sources say.
    private static void WriteHeight(SixLabors.ImageSharp.Image<Rgba32>? height, string normalFile, string heightFile, string depthFile)
    {
        var depth = 0f;
        if (height is not null && File.Exists(normalFile))
        {
            using var normal = Image.Load<Rgba32>(normalFile);
            depth = Stretched(height, normal);
            ImageExtensions.SaveAsPng(height, heightFile);
        }
        height?.Dispose();
        File.WriteAllText(depthFile, depth.ToString(CultureInfo.InvariantCulture));

        static float Stretched(SixLabors.ImageSharp.Image<Rgba32> height, SixLabors.ImageSharp.Image<Rgba32> normal)
        {
            var levels = new int[256];
            height.ProcessPixelRows(rows =>
            {
                for (var y = 0; y < rows.Height; y++)
                    foreach (ref readonly var pixel in rows.GetRowSpan(y)) levels[pixel.R]++;
            });
            var (low, high) = (Percentile(0.005f), Percentile(0.995f));
            if (high <= low) return 0f;
            height.ProcessPixelRows(rows =>
            {
                for (var y = 0; y < rows.Height; y++)
                    foreach (ref var pixel in rows.GetRowSpan(y))
                    {
                        var level = (byte)Math.Clamp((pixel.R - low) * 255 / (high - low), 0, 255);
                        pixel = new Rgba32(level, level, level);
                    }
            });
            return DepthOf(height, normal);

            int Percentile(float share)
            {
                var left = (long)(share * height.Width * height.Height);
                for (var i = 0; i < 256; i++)
                    if ((left -= levels[i]) < 0) return i;
                return 255;
            }
        }
    }

    // Green points up the image.
    private static (float X, float Y) Slope(Rgba32 normal)
    {
        var (x, y) = (normal.R / 127.5f - 1f, normal.G / 127.5f - 1f);
        var z = MathF.Sqrt(MathF.Max(0.05f, 1f - x * x - y * y));
        return (-x / z, y / z);
    }

    /// <summary>How deep the relief of a height map is in widths of it, for its slopes to be those of its normal map; 0 when they don't match.</summary>
    internal static float DepthOf(SixLabors.ImageSharp.Image<Rgba32> height, SixLabors.ImageSharp.Image<Rgba32> normal)
    {
        const int size = 256;
        using var heights = height.Clone(p => p.Resize(size, size));
        using var normals = normal.Clone(p => p.Resize(size, size));
        var (matched, steepness, wanted) = (0.0, 0.0, 0.0);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var slope = Slope(normals[x, y]);
            var across = (heights[(x + 1) % size, y].R - heights[(x + size - 1) % size, y].R) * (size / 510f);
            var down = (heights[x, (y + 1) % size].R - heights[x, (y + size - 1) % size].R) * (size / 510f);
            matched += across * slope.X + down * slope.Y;
            steepness += across * across + down * down;
            wanted += slope.X * slope.X + slope.Y * slope.Y;
        }
        return matched > 0.25 * Math.Sqrt(steepness * wanted) ? (float)(matched / steepness) : 0f;
    }

    private static void Unpack(ZipArchive zip, string[] saved)
    {
        using var archive = zip;
        Directory.CreateDirectory(Path.GetDirectoryName(saved[0])!);
        using var occlusion = Map("_AmbientOcclusion");
        using var roughness = Map("_Roughness");
        using var metalness = Map("_Metalness");
        using var normal = Map("_NormalGL");
        using var color = Map("_Color") ?? throw new InvalidDataException("The archive has no colour image.");
        using var opacity = Map("_Opacity");
        if (normal is not null) ImageExtensions.SaveAsPng(normal, saved[1]);
        if (roughness is not null)
        {
            using var orm = new SixLabors.ImageSharp.Image<Rgba32>(roughness.Width, roughness.Height);
            for (var y = 0; y < orm.Height; y++)
            for (var x = 0; x < orm.Width; x++)
                orm[x, y] = new Rgba32(At(occlusion, x, y, 255), roughness[x, y].R, At(metalness, x, y, 0));
            ImageExtensions.SaveAsPng(orm, saved[2]);
        }
        if (opacity is not null)
            for (var y = 0; y < color.Height; y++)
            for (var x = 0; x < color.Width; x++)
                color[x, y] = color[x, y] with { A = At(opacity, x, y, 255) };
        // Last, since it stands for all of them having been saved.
        ImageExtensions.SaveAsPng(color, saved[0]);

        SixLabors.ImageSharp.Image<Rgba32>? Map(string suffix) => Cc0Library.Map(zip, suffix);

        static byte At(SixLabors.ImageSharp.Image<Rgba32>? map, int x, int y, byte otherwise) =>
            map is null || x >= map.Width || y >= map.Height ? otherwise : map[x, y].R;
    }

    private static SixLabors.ImageSharp.Image<Rgba32>? Map(ZipArchive zip, string suffix)
    {
        var entry = zip.Entries.FirstOrDefault(e => Path.GetFileNameWithoutExtension(e.Name).EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        if (entry.Length > MaxDownload) throw new InvalidDataException("An image in the archive is too large.");
        using var stream = entry.Open();
        return Image.Load<Rgba32>(stream);
    }

    /// <summary>
    ///     Rewrites a glTF file into ones that hold what's wanted of it: every object without its lower levels of detail, or one
    ///     file for each object, moved to the origin.
    /// </summary>
    public static List<string> Prepare(string gltf, bool split)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(gltf))!.AsObject();
        var nodes = root["nodes"] as JsonArray ?? [];
        if (root["scenes"]?[(int?)root["scene"] ?? 0]?["nodes"] is not JsonArray tops) return [gltf];
        var kept = tops.Select(n => (int)n!).Where(n => !LowerDetail().IsMatch(nodes[n]!["name"]?.ToString() ?? "")).ToArray();
        if (kept.Length == 0 || !split && kept.Length == tops.Count) return [gltf];

        var stem = Path.Combine(Path.GetDirectoryName(gltf)!, Path.GetFileNameWithoutExtension(gltf));
        if (!split || kept.Length == 1) return [Written(kept, $"{stem}_whole.gltf")];
        return [.. kept.Select(n => Written([n], $"{stem}_{Safe(nodes[n]!["name"]?.ToString() ?? $"part{n}")}.gltf"))];

        string Written(int[] top, string path)
        {
            var copy = root.DeepClone().AsObject();
            copy["scene"] = 0;
            copy["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray([.. top.Select(n => (JsonNode)n)]) });
            if (split && copy["nodes"]![top[0]] is JsonObject node && node["matrix"] is null)
            {
                var (min, max) = BoundsOf(copy, node);
                var scale = node["scale"] is JsonArray s ? s.Select(v => (float)v!).ToArray() : [1f, 1f, 1f];
                // Around its own origin when that's within it, else around its middle at the bottom.
                var isAway = min[0] > 0f || max[0] < 0f || min[2] > 0f || max[2] < 0f;
                node["translation"] = isAway
                    ? new JsonArray(-(min[0] + max[0]) * 0.5f * scale[0], -min[1] * scale[1], -(min[2] + max[2]) * 0.5f * scale[2])
                    : new JsonArray(0f, 0f, 0f);
            }
            File.WriteAllText(path, copy.ToJsonString());
            return path;
        }

        static (float[] Min, float[] Max) BoundsOf(JsonObject gltf, JsonObject node)
        {
            float[] min = [float.MaxValue, float.MaxValue, float.MaxValue], max = [float.MinValue, float.MinValue, float.MinValue];
            if ((int?)node["mesh"] is { } mesh)
                foreach (var primitive in gltf["meshes"]![mesh]!["primitives"]!.AsArray())
                {
                    var accessor = gltf["accessors"]![(int)primitive!["attributes"]!["POSITION"]!]!;
                    for (var i = 0; i < 3 && accessor["min"] is not null; i++)
                        (min[i], max[i]) = (MathF.Min(min[i], (float)accessor["min"]![i]!), MathF.Max(max[i], (float)accessor["max"]![i]!));
                }
            return min[0] <= max[0] ? (min, max) : ([0f, 0f, 0f], [0f, 0f, 0f]);
        }
    }

    private static (string Source, string Name) Parse(string id)
    {
        var parts = id.Split(':', 2);
        if (parts.Length != 2 || parts[0].ToLowerInvariant() is not (PolyHaven or AmbientCg or Openverse) || !PlainName().IsMatch(parts[1]))
            throw new ArgumentException($"'{id}' isn't an id. Ids look like polyhaven:boulder_01 or ambientcg:Bricks076A, see search_cc0.");
        return (parts[0].ToLowerInvariant(), parts[1]);
    }

    private static List<string> Strings(JsonNode? list) => (list as JsonArray)?.Select(t => t!.ToString()).ToList() ?? [];

    private static string Safe(string name) => Regex.Replace(name, "[^A-Za-z0-9_-]", "_");

    // The names of files come from the server, so they aren't trusted to stay in the folder.
    private static string Inside(string folder, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(folder, relative));
        return full.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full : throw new InvalidDataException($"'{relative}' leads out of its folder.");
    }

    // Two agents can want the same asset at once.
    private async Task Once(string file, Func<Task> make, CancellationToken cancelled)
    {
        var gate = _busy.GetOrAdd(file, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(cancelled);
        try
        {
            if (!File.Exists(file)) await make();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<JsonObject> JsonAt(string url)
    {
        var fetch = _json.GetOrAdd(url, u => new Lazy<Task<JsonObject>>(async () => JsonNode.Parse(await (u.StartsWith(OpenverseApi, StringComparison.Ordinal) ? KeptBytesAt(u) : BytesAt(u, CancellationToken.None)))!.AsObject()));
        try
        {
            return await fetch.Value;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            _json.TryRemove(url, out _);
            throw new InvalidOperationException($"Couldn't get {url}: {ex.Message}");
        }
    }

    private async Task<byte[]> KeptBytesAt(string url)
    {
        var file = Path.Combine(folder, Openverse, "answers", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24] + ".json");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < OpenverseKept) return await File.ReadAllBytesAsync(file);
        var bytes = await BytesAt(url, CancellationToken.None);
        using (JsonDocument.Parse(bytes)) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Under a name of its own, as other editors keep theirs here too.
        var part = $"{file}.{Guid.NewGuid():N}";
        await File.WriteAllBytesAsync(part, bytes);
        File.Move(part, file, overwrite: true);
        return bytes;
    }

    // The key of the user's account, or null without one.
    private async Task<string?> OpenverseToken(CancellationToken cancelled)
    {
        if (Environment.GetEnvironmentVariable(OpenverseIdVariable) is not { Length: > 0 } id || Environment.GetEnvironmentVariable(OpenverseSecretVariable) is not { Length: > 0 } secret) return null;
        await _signingIn.WaitAsync(cancelled);
        try
        {
            if (_openverseToken.Until > DateTime.UtcNow) return _openverseToken.Token;
            using var form = new FormUrlEncodedContent([new("grant_type", "client_credentials"), new("client_id", id), new("client_secret", secret)]);
            using var response = await _http.PostAsync($"{OpenverseApi}auth_tokens/token/", form, cancelled);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Openverse didn't take the key in {OpenverseIdVariable} and {OpenverseSecretVariable} ({(int)response.StatusCode}).");
            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancelled))!;
            _openverseToken = (answer["access_token"]!.ToString(), DateTime.UtcNow.AddSeconds((double)answer["expires_in"]! * 0.9));
            return _openverseToken.Token;
        }
        finally
        {
            _signingIn.Release();
        }
    }

    /// <summary>Why a site that got too many requests says no, and what to do.</summary>
    internal static string TooMany(string host, TimeSpan? wait) =>
        $"{host} takes no more requests{(wait is { } time ? time.TotalMinutes < 90 ? $" for {Math.Ceiling(time.TotalMinutes):0} minutes" : $" for {Math.Ceiling(time.TotalHours):0} hours" : " for now")}."
        + (host == "api.openverse.org" ? $" Without an account it allows 10 searches a day. Searches made before still work. The user can register for free (docs.openverse.org/api/reference/authentication_and_throttling.html) and set {OpenverseIdVariable} and {OpenverseSecretVariable} for the editor." : "");

    private async Task DownloadTo(string url, string path, CancellationToken cancelled)
    {
        if (File.Exists(path)) return;
        var bytes = await BytesAt(url, cancelled);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path + ".part", bytes, cancelled);
        File.Move(path + ".part", path, overwrite: true);
    }

    private async Task<byte[]> BytesAt(string url, CancellationToken cancelled)
    {
        var uri = new Uri(url);
        if (uri.Scheme != Uri.UriSchemeHttps || !Hosts.Contains(uri.Host)) throw new InvalidDataException($"Won't download from {uri.Host}.");
        await _downloads.WaitAsync(cancelled);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (url.StartsWith(OpenverseApi, StringComparison.Ordinal) && await OpenverseToken(cancelled) is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancelled);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new HttpRequestException(TooMany(uri.Host, response.Headers.RetryAfter?.Delta));
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxDownload) throw new InvalidDataException($"{url} is too large.");
            return await response.Content.ReadAsByteArrayAsync(cancelled);
        }
        finally
        {
            _downloads.Release();
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex PlainName();

    [GeneratedRegex("_LOD[1-9]", RegexOptions.IgnoreCase)]
    private static partial Regex LowerDetail();
}
