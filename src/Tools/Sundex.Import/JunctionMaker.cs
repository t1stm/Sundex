using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Import;

/// <summary>Gives junctions the signals, signs and forbidden turns that the map has.</summary>
internal static class JunctionMaker
{
    private const float CellSize = 64f;

    // Signals stand up to this far before a junction.
    private const float SignReach = 25f;

    // The carriageways of a large crossing are junctions of their own, with one set of signals.
    private const float SameCrossing = 32f;

    /// <summary>What was chosen for a junction while it's being put together.</summary>
    private sealed class Choice
    {
        public JunctionControl Control;
        public bool StopLines = true;
        public readonly HashSet<TurnBan> Bans = [];
    }

    public static void AddTo(Level level, World world, List<MapSign> signs, List<MapBan> bans)
    {
        world.Roads.Sync(level);
        var found = world.Roads.JunctionsAt([.. signs.Select(s => s.At), .. bans.Select(b => b.Via)], SignReach + 15f);
        var cells = found.ToLookup(j => CellOf(j.Position));
        var choices = new Dictionary<RoadJunction, Choice>();

        foreach (var sign in signs.OrderBy(s => s.Control))
            if (Ahead(sign.At, sign.Control == JunctionControl.Signals ? SignReach : 12f) is { } junction) Of(junction).Control = sign.Control;
        foreach (var junction in found)
        {
            if (junction.IsJoint || choices.TryGetValue(junction, out var own) && own.Control != JunctionControl.Auto) continue;
            if (Near(junction.Position, SameCrossing).Any(other => choices.TryGetValue(other, out var there) && there is { Control: JunctionControl.Signals, StopLines: true }))
                (Of(junction).Control, Of(junction).StopLines) = (JunctionControl.Signals, false);
        }
        foreach (var ban in bans)
        {
            if (Nearest(ban.Via, 6f) is not { } junction) continue;
            var from = ArmFor(junction, ban.From, ban.Via, into: true);
            var to = ArmFor(junction, ban.To, ban.Via, into: false);
            if (from is null || to is null || from == to) continue;
            if (!ban.IsOnly) Of(junction).Bans.Add(new TurnBan(from.SplineId, from.Forward, to.SplineId, !to.Forward));
            else
                foreach (var arm in junction.Arms)
                    if (arm != to && arm != from && arm.Out.Length > 0) Of(junction).Bans.Add(new TurnBan(from.SplineId, from.Forward, arm.SplineId, !arm.Forward));
        }

        // Some of them leave no way out, most often where a turn was split up between junctions.
        foreach (var (junction, choice) in choices)
            foreach (var arm in junction.Arms)
                if (junction.Arms.All(to => to == arm || to.Out.Length == 0 || choice.Bans.Contains(new TurnBan(arm.SplineId, arm.Forward, to.SplineId, !to.Forward))))
                    choice.Bans.RemoveWhere(ban => ban.From == arm.SplineId && ban.FromForward == arm.Forward);
        foreach (var (junction, choice) in choices.OrderBy(c => c.Key.Position.X).ThenBy(c => c.Key.Position.Y))
            if (new LevelJunction { Position = junction.Position, Control = choice.Control, StopLines = choice.StopLines, Bans = [.. choice.Bans] } is { IsPlain: false } settings)
                level.Junctions.Add(settings);

        Choice Of(RoadJunction junction) => choices.TryGetValue(junction, out var choice) ? choice : choices[junction] = new Choice();

        IEnumerable<RoadJunction> Near(Vector2 at, float reach)
        {
            var (x, z) = CellOf(at);
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
                foreach (var junction in cells[(x + dx, z + dz)])
                    if ((junction.Position - at).LengthSquared <= reach * reach) yield return junction;
        }

        // The next junction for those who come past a place, along the road that it's on.
        RoadJunction? Ahead(Vector2 at, float reach)
        {
            RoadJunction? best = null;
            foreach (var junction in Near(at, CellSize))
            {
                if (junction.IsJoint) continue;
                foreach (var arms in junction.Arms.GroupBy(a => a.Path))
                {
                    if (!arms.Key.TryLocate(at, out var along, out _)) continue;
                    var (arm, away) = arms.Select(a => (Arm: a, Away: Before(a, along))).MaxBy(a => a.Away);
                    if (away > reach || away > 0f && arm.In.Length == 0) continue;
                    (best, reach) = (junction, MathF.Max(away, 0f));
                }
            }
            return best;
        }

        RoadJunction? Nearest(Vector2 at, float reach) => Near(at, CellSize).Select(j => (Junction: j, Away: MathF.Max(0f, (j.Position - at).Length - j.Radius), Middle: (j.Position - at).Length))
            .Where(j => j.Away <= reach).OrderBy(j => j.Away).ThenBy(j => j.Middle).Select(j => j.Junction).FirstOrDefault();
    }

    // How far one still has to drive to the junction from there. Negative for past where it starts.
    private static float Before(JunctionArm arm, float along)
    {
        var away = (arm.Along - along) * (arm.Forward ? 1f : -1f);
        return arm.Path.Closed ? away - MathF.Round(away / arm.Path.Length) * arm.Path.Length : away;
    }

    // The arm that a way of the map leads to the junction as, or away from it.
    private static JunctionArm? ArmFor(RoadJunction junction, List<Vector2> way, Vector2 via, bool into)
    {
        var next = way[0] == via ? way[1] : way[^2];
        var direction = Vector2.Normalize(into ? via - next : next - via);
        JunctionArm? best = null;
        var most = 0.75f;
        foreach (var arm in junction.Arms)
        {
            if ((into ? arm.In : arm.Out).Length == 0) continue;
            var straight = Vector2.Dot(into ? arm.Into : -arm.Into, direction);
            if (straight > most && Lines.DistanceToLine(way, arm.At) < 6f) (best, most) = (arm, straight);
        }
        return best;
    }

    private static (int X, int Z) CellOf(Vector2 at) => ((int)MathF.Floor(at.X / CellSize), (int)MathF.Floor(at.Y / CellSize));
}
