namespace Sundex.Render3D.Landscape.Levels;

/// <summary>A <see cref="RoadProfile" /> as <c>level.snx.json</c> holds it.</summary>
internal sealed class RoadDto
{
    private const int MaxDetails = 65536;
    private const float MaxOffset = 100f;

    /// <summary>The name of a <see cref="RoadTexture" />, or the ID of a textured material.</summary>
    public string? Surface { get; set; }

    public string? SidewalkSurface { get; set; }
    public string? CurbSurface { get; set; }

    /// <summary>The lanes from left to right, as <see cref="RoadLanes.Write" /> has them.</summary>
    public string[]? LaneList { get; set; }

    public float? Offset { get; set; }

    /// <summary>The ID of another road and the first of its lanes that this road's lanes go on as.</summary>
    public string? StartOn { get; set; }

    public string? FinishOn { get; set; }
    public bool? LaneLines { get; set; }

    /// <summary>How many lanes there are and what's painted in the middle, in levels from before lanes had directions.</summary>
    public int? Lanes { get; set; }

    public string? CentreLine { get; set; }
    public bool? EdgeLines { get; set; }
    public bool? YellowCentreLine { get; set; }
    public float? LeftSidewalk { get; set; }
    public float? RightSidewalk { get; set; }
    public float? CurbHeight { get; set; }
    public float? Shoulder { get; set; }
    public float? Wear { get; set; }
    public float? RailGauge { get; set; }
    public List<DetailDto>? Details { get; set; }
    public List<StretchDto>? Stretches { get; set; }

    /// <summary>Where each bridge starts and ends, one after another.</summary>
    public float[]? Bridges { get; set; }

    /// <summary>How each bridge is built, unless they're all modern.</summary>
    public string[]? BridgeStyles { get; set; }

    internal sealed class DetailDto
    {
        public Guid? Id { get; set; }
        public string? Kind { get; set; }
        public float Along { get; set; }
        public float Side { get; set; }
        public float? Size { get; set; }
        public float? Depth { get; set; }
        public float? Rotation { get; set; }
        public float? Stretch { get; set; }
        public bool? Scattered { get; set; }
    }

    internal sealed class StretchDto
    {
        public float From { get; set; }
        public float To { get; set; }
        public float? LeftSidewalk { get; set; }
        public float? RightSidewalk { get; set; }
    }

    public static RoadDto From(RoadProfile road)
    {
        var dto = new RoadDto
        {
            Surface = Write(road.Surface), SidewalkSurface = Write(road.SidewalkSurface), CurbSurface = Write(road.CurbSurface),
            LaneList = [.. road.Lanes.Select(lane => RoadLanes.Write(lane))], Offset = road.Offset != 0f ? road.Offset : null,
            StartOn = Write(road.StartOn), FinishOn = Write(road.FinishOn), LaneLines = road.LaneLines, EdgeLines = road.EdgeLines,
            YellowCentreLine = road.YellowCentreLine ? true : null, LeftSidewalk = road.LeftSidewalk, RightSidewalk = road.RightSidewalk,
            CurbHeight = road.CurbHeight, Shoulder = road.Shoulder, Wear = road.Wear,
            RailGauge = road.HasRails ? road.RailGauge : null
        };
        if (road.Details.Count > 0)
        {
            dto.Details = new List<DetailDto>(road.Details.Count);
            foreach (var d in road.Details)
                dto.Details.Add(new DetailDto
                {
                    Id = d.Id, Kind = Name(d.Kind), Along = d.Along, Side = d.Side, Size = d.Size, Depth = d.Depth != 0f ? d.Depth : null,
                    Rotation = d.Rotation != 0f ? d.Rotation : null, Stretch = d.Stretch != 1f ? d.Stretch : null,
                    Scattered = d.Scattered ? true : null
                });
        }
        if (road.Stretches.Count > 0)
        {
            dto.Stretches = new List<StretchDto>(road.Stretches.Count);
            foreach (var s in road.Stretches)
                dto.Stretches.Add(new StretchDto { From = s.From, To = s.To, LeftSidewalk = s.LeftSidewalk, RightSidewalk = s.RightSidewalk });
        }
        if (road.Bridges.Count > 0) dto.Bridges = [.. road.Bridges.SelectMany(b => (float[])[b.From, b.To])];
        if (road.Bridges.Any(b => b.Style != BridgeStyle.Modern)) dto.BridgeStyles = [.. road.Bridges.Select(b => Name(b.Style))];
        return dto;
    }

    public RoadProfile ToProfile(string owner, SurfaceMaterialTable materials)
    {
        var defaults = RoadProfile.Country;
        if (Details is { Count: > MaxDetails } || Stretches is { Count: > MaxDetails } || Bridges is { Length: > MaxDetails })
            throw new InvalidDataException($"{owner} has too many road details.");
        var details = new List<RoadDetail>(Details?.Count ?? 0);
        foreach (var d in Details ?? [])
        {
            if (!float.IsFinite(d.Along) || !float.IsFinite(d.Side)) throw new InvalidDataException($"{owner} has a road detail that is nowhere.");
            var kind = Parse(d.Kind, RoadDetailKind.Pothole, owner);
            var usual = RoadDetail.Create(kind, d.Along, d.Side);
            details.Add(usual with
            {
                Id = d.Id ?? usual.Id, Size = Clamp(d.Size, usual.Size, 0.05f, 20f), Depth = Clamp(d.Depth, 0f, 0f, 0.3f),
                Rotation = Clamp(d.Rotation, 0f, -360f, 360f), Stretch = Clamp(d.Stretch, 1f, 0.1f, 10f), Scattered = d.Scattered ?? false
            });
        }
        var stretches = new List<RoadStretch>(Stretches?.Count ?? 0);
        foreach (var s in Stretches ?? [])
        {
            if (!float.IsFinite(s.From) || !float.IsFinite(s.To)) throw new InvalidDataException($"{owner} has a sidewalk stretch that is nowhere.");
            stretches.Add(new RoadStretch(s.From, s.To, s.LeftSidewalk is { } l ? Clamp(l, 0f, 0f, 30f) : null,
                s.RightSidewalk is { } r ? Clamp(r, 0f, 0f, 30f) : null));
        }
        if (Bridges is { } ends && (ends.Length % 2 != 0 || Array.Exists(ends, end => !float.IsFinite(end))))
            throw new InvalidDataException($"{owner} has a bridge that is nowhere.");
        var bridges = new RoadBridge[(Bridges?.Length ?? 0) / 2];
        for (var i = 0; i < bridges.Length; i++) bridges[i] = new RoadBridge(Bridges![i * 2], Bridges[i * 2 + 1], Parse(BridgeStyles?.ElementAtOrDefault(i), BridgeStyle.Modern, owner));
        var centre = Parse(CentreLine, RoadLine.Dashed, owner);
        return new RoadProfile
        {
            Surface = Read(Surface, defaults.Surface, owner, materials),
            SidewalkSurface = Read(SidewalkSurface, defaults.SidewalkSurface, owner, materials),
            CurbSurface = Read(CurbSurface, defaults.CurbSurface, owner, materials),
            Lanes = LaneList is { Length: > 0 and <= RoadLanes.Most } list ? Array.ConvertAll(list, lane => RoadLanes.Read(lane, owner))
                : LaneList is { Length: > RoadLanes.Most } ? throw new InvalidDataException($"{owner} has more than {RoadLanes.Most} lanes.")
                : Lanes is { } count ? RoadLanes.FromCount(count, centre) : defaults.Lanes,
            Offset = Clamp(Offset, 0f, -MaxOffset, MaxOffset),
            StartOn = ReadLane(StartOn, owner),
            FinishOn = ReadLane(FinishOn, owner),
            LaneLines = LaneLines ?? (centre != RoadLine.None || Lanes > 2),
            EdgeLines = EdgeLines ?? defaults.EdgeLines,
            YellowCentreLine = YellowCentreLine ?? false,
            LeftSidewalk = Clamp(LeftSidewalk, 0f, 0f, 30f),
            RightSidewalk = Clamp(RightSidewalk, 0f, 0f, 30f),
            CurbHeight = Clamp(CurbHeight, defaults.CurbHeight, 0f, 1f),
            Shoulder = Clamp(Shoulder, defaults.Shoulder, 0f, 10f),
            Wear = Clamp(Wear, defaults.Wear, 0f, 1f),
            RailGauge = Clamp(RailGauge, 0f, 0f, 3f),
            Details = details,
            Stretches = stretches,
            Bridges = bridges
        };
    }

    private static string? Write(LanePlace? lane) => lane is { } there ? $"{there.Road} {there.Lane}" : null;

    private static LanePlace? ReadLane(string? text, string owner)
    {
        if (text is null) return null;
        if (text.Split(' ') is [var road, var lane] && Guid.TryParse(road, out var id) && int.TryParse(lane, out var index) && index is >= 0 and < RoadLanes.Most)
            return new LanePlace(id, index);
        throw new InvalidDataException($"{owner} goes on from an unknown lane '{text}'.");
    }

    private static string Write(RoadSurface surface) => surface.MaterialId is { } id ? id.ToString() : Name(surface.Texture);

    private static RoadSurface Read(string? text, RoadSurface usual, string owner, SurfaceMaterialTable materials)
    {
        if (text is null) return usual;
        if (!int.TryParse(text, out var id)) return new RoadSurface(Parse(text, usual.Texture, owner));
        if (id is < 0 or >= SurfaceMaterialTable.Capacity || !materials.Contains((byte)id))
            throw new InvalidDataException($"{owner} is paved with unknown material ID {id}.");
        return new RoadSurface(usual.Texture, (byte)id);
    }

    private static string Name<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static T Parse<T>(string? text, T usual, string owner) where T : struct, Enum
    {
        if (text is null) return usual;
        if (Enum.TryParse<T>(text, ignoreCase: true, out var value) && Enum.IsDefined(value)) return value;
        throw new InvalidDataException($"{owner} has an unknown {typeof(T).Name} '{text}'.");
    }

    private static float Clamp(float? value, float usual, float min, float max) =>
        value is { } v && float.IsFinite(v) ? Math.Clamp(v, min, max) : usual;
}
