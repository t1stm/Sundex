using System.Globalization;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>A <see cref="LevelJunction" /> as <c>level.snx.json</c> holds it.</summary>
internal sealed class JunctionDto
{
    private const int MostWays = 1024;

    public Guid? Id { get; set; }
    public float[]? Position { get; set; }
    public string? Control { get; set; }
    public bool? StopLines { get; set; }
    public bool? Arrows { get; set; }
    public bool? GuideLines { get; set; }

    /// <summary>Two roads each: one and the other that it may not go to. Each is its spline's ID, then &gt; or &lt; for the way along it.</summary>
    public string[][]? Bans { get; set; }

    /// <summary>A lane each and then those that it leads to. Each is a road as in <see cref="Bans" /> with the lane's number after it.</summary>
    public string[][]? Routes { get; set; }

    public static JunctionDto From(LevelJunction junction) => new()
    {
        Id = junction.Id, Position = [junction.Position.X, junction.Position.Y],
        Control = junction.Control == JunctionControl.Auto ? null : junction.Control.ToString().ToLowerInvariant(),
        StopLines = junction.StopLines ? null : false, Arrows = junction.Arrows, GuideLines = junction.GuideLines ? true : null,
        Bans = junction.Bans.Count == 0 ? null : [.. junction.Bans.Select(b => (string[])[Write(b.From, b.FromForward), Write(b.To, b.ToForward)])],
        Routes = junction.Routes.Count == 0 ? null : [.. junction.Routes.Select(r => (string[])[Write(r.From), .. r.To.Select(Write)])]
    };

    public LevelJunction ToJunction()
    {
        if (Position is not { Length: 2 } || !Array.TrueForAll(Position, float.IsFinite)) throw new InvalidDataException("A junction is nowhere.");
        if (Bans is { Length: > MostWays } || Routes is { Length: > MostWays }) throw new InvalidDataException("A junction has too many lanes.");
        var control = JunctionControl.Auto;
        if (Control is not null && (!Enum.TryParse(Control, ignoreCase: true, out control) || !Enum.IsDefined(control)))
            throw new InvalidDataException($"A junction has an unknown control '{Control}'.");
        return new LevelJunction
        {
            Id = Id ?? Guid.NewGuid(), Position = new Vector2(Position[0], Position[1]), Control = control, StopLines = StopLines ?? true, Arrows = Arrows,
            GuideLines = GuideLines ?? false,
            Bans = Array.ConvertAll(Bans ?? [], ban =>
            {
                if (ban is not { Length: 2 }) throw new InvalidDataException("A junction bans a turn that isn't from one road to another.");
                var (from, to) = (Read(ban[0]), Read(ban[1]));
                return new TurnBan(from.Road, from.Forward, to.Road, to.Forward);
            }),
            Routes = Array.ConvertAll(Routes ?? [], route =>
            {
                if (route is not { Length: >= 1 and <= MostWays }) throw new InvalidDataException("A junction has a way without a lane.");
                return new LaneRoute(Read(route[0]), Array.ConvertAll(route[1..], Read));
            })
        };
    }

    private static string Write(Guid road, bool forward) => $"{road:N}{(forward ? '>' : '<')}";
    private static string Write(LaneRef lane) => Write(lane.Road, lane.Forward) + lane.Lane.ToString(CultureInfo.InvariantCulture);

    private static LaneRef Read(string? text)
    {
        if (text is { Length: >= 33 } && Guid.TryParseExact(text[..32], "N", out var road) && (text[32] is '>' or '<'))
        {
            if (text.Length == 33) return new LaneRef(road, 0, text[32] == '>');
            if (int.TryParse(text[33..], NumberStyles.None, CultureInfo.InvariantCulture, out var lane) && lane < RoadLanes.Most) return new LaneRef(road, lane, text[32] == '>');
        }
        throw new InvalidDataException($"A junction has an unknown lane '{text}'.");
    }
}
