using System.ComponentModel;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        // Of a frame. The user's view goes on meanwhile.
        private const double SettleMs = 6;

        [McpServerTool, Description("Drops objects by physics and tells where they come to rest. Without 'ids' and 'where' it lets all objects with static: false go, to find those that fall over, slide or are pushed out of something. With them only those fall, static ones too, onto everything around them: create props a few centimetres above a table or floor, then settle them with 'apply'. Without 'apply' nothing changes in the level.")]
        public Task<string> settle_objects(Guid[]? ids = null, [Description("Instead of ids: which objects. All that's given has to fit.")] EntityFilter? where = null,
            [Description("Up to 20")] float seconds = 4f,
            [Description("Put the objects where they come to rest, as one edit")] bool apply = false,
            [Description("Metres that an object has to move, or tens of degrees it has to turn, to be listed")] float tolerance = 0.05f, CancellationToken cancelled = default) =>
            InBackground("settle_objects", new { ids, where, seconds, apply, tolerance }, () => Settle(ids, where, seconds, apply, tolerance), cancelled);

        private async Task<string> Settle(Guid[]? ids, EntityFilter? where, float seconds, bool apply, float tolerance)
        {
            if (!float.IsFinite(seconds) || seconds <= 0f || seconds > 20f) throw new ArgumentException("'seconds' must be above 0 and 20 at most.");
            if (ids is not null && where is not null) throw new ArgumentException("Give 'ids' or 'where', not both.");
            var (level, settling) = await scene.OnMainThread(() =>
            {
                LevelObject[] movers;
                if (ids is not null) movers = [.. ObjectsOf([.. ids.Distinct()])];
                else if (where is { IsEmpty: false }) movers = [.. Matching(EntityKind.Named("object"), where).Select(m => (LevelObject)m.Item)];
                else movers = [.. Level.Objects.Where(o => !o.Static && o.Collider != ColliderMode.None)];
                movers = [.. movers.Where(o => o.Mesh.Length > 0)];
                if (movers.Length == 0) throw new ArgumentException("There's no object with a mesh to settle.");

                // What belongs to an object that falls comes along with it, so it mustn't hold that up.
                var falling = movers.Select(o => o.Id).ToHashSet();
                var carried = Descendants(falling).Select(o => o.Id).ToHashSet();
                var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                foreach (var mover in movers) (min, max) = (Vector3.ComponentMin(min, mover.Position), Vector3.ComponentMax(max, mover.Position));
                (min, max) = (min - new Vector3(5f, 30f, 5f), max + new Vector3(5f));
                var others = Level.Objects.Where(o =>
                {
                    if (o.Collider == ColliderMode.None || o.Mesh.Length == 0 || falling.Contains(o.Id) || carried.Contains(o.Id)) return false;
                    var (center, radius) = SphereOf(o);
                    return (Vector3.Clamp(center, min, max) - center).Length <= radius;
                });
                return (Level, new Settling(scene._runtime.World, scene._runtime.OpenAsset, movers, others, seconds));
            });
            try
            {
                while (!await scene.OnMainThread(() => Level == level ? settling.Advance(SettleMs) : throw new InvalidOperationException("Another level was opened meanwhile.")))
                {
                }
                return await Do(() =>
                {
                    var rests = settling.Result();
                    var edit = 0;
                    var changedSince = 0;
                    if (apply)
                    {
                        var kind = EntityKind.Named("object");
                        var command = new EntitiesCommand(scene._runtime, $"Settle {kind.Counted(rests.Count)}", Stale);
                        var listed = rests.Select(r => r.Object.Id.ToString()).ToHashSet();
                        foreach (var rest in rests)
                        {
                            if (rest.IsLost || rest is { Moved: < 0.0005f, Turned: < 0.05f }) continue;
                            if (!ReferenceEquals(scene._runtime.FindObject(rest.Object.Id)?.Data, rest.Object))
                            {
                                changedSince++;
                                continue;
                            }
                            var after = rest.Object with { Position = rest.Position, Rotation = EulerAngles.FromMatrix(Matrix3.CreateFromQuaternion(rest.Rotation), rest.Object.Rotation) };
                            command.Apply(kind, rest.Object, after);
                            RecordOverride(after);
                            CarryChildren(command, rest.Object, after, listed);
                        }
                        if (command.Count > 0) edit = Commit(command.Description, [command]);
                    }
                    var moved = rests.Where(r => r.IsLost || r.Moved > tolerance || r.Turned > tolerance * 100f).OrderByDescending(r => r.Moved).ToArray();
                    return new
                    {
                        edit, settled = rests.Count, movedCount = moved.Length, lost = moved.Count(r => r.IsLost), stillMoving = rests.Count(r => r.StillMoves),
                        changedMeanwhile = changedSince > 0 ? changedSince : (int?)null,
                        moved = moved.Take(100).Select(r => new
                        {
                            r.Object.Id, r.Object.Name, r.Object.Mesh, from = ToArray(r.Object.Position), to = r.IsLost ? null : ToArray(r.Position),
                            metres = r.IsLost ? (float?)null : MathF.Round(r.Moved, 3), degrees = MathF.Round(r.Turned, 1), fellOutOfTheWorld = r.IsLost ? true : (bool?)null
                        }),
                        withoutCollision = settling.Failed.Count > 0 ? settling.Failed.Take(50).Select(f => new { f.Object.Id, f.Object.Name, error = f.Error }) : null
                    };
                });
            }
            finally
            {
                await DisposeOnMain(settling);
            }
        }

        // The physics belongs to the main thread. With the server off nobody else runs that queue, and it's idle.
        private async Task DisposeOnMain(IDisposable settling)
        {
            try
            {
                await scene.OnMainThread(() =>
                {
                    settling.Dispose();
                    return 0;
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                settling.Dispose();
            }
        }

        [McpServerTool(ReadOnly = true), Description("The level surfaces of an object's model that things can stand on, largest first: floors, stairs, tables, shelves, mantels, window sills. Each has a place on it ('at'), the rectangle around it as [x, z, width, depth, yaw], its area, and the free height above 'at' up to the next part of the same model (none if open). Other objects that stand on it aren't considered.")]
        public async Task<string> list_surfaces(string id, [Description("Square metres")] float minArea = 0.02f, [Description("Metres of free height it needs")] float minFree = 0.1f,
            [Description("Only those from this height up, in the level's metres")] float? fromY = null, [Description("Only those up to this height")] float? toY = null, int limit = 60)
        {
            var (mesh, matrix, yaw) = await scene.OnMainThread(() =>
            {
                if (Find(id).Item is not LevelObject { Mesh.Length: > 0 } obj) throw new ArgumentException($"{id} isn't an object with a mesh.");
                using var stream = scene._runtime.OpenAsset(obj.Mesh);
                return (CookedMesh.Read(stream), obj.BuildWorldMatrix(), obj.Rotation.Y);
            });
            var found = await Task.Run(() => LevelSurface.Of(mesh, matrix, yaw, minArea, minFree));
            found.RemoveAll(s => s.At.Y < fromY || s.At.Y > toY);
            return McpJson.Write(new
            {
                total = found.Count,
                surfaces = found.Take(Math.Clamp(limit, 1, 500)).Select(s => new
                {
                    at = ToArray(s.At), rectangle = new[] { s.Middle.X, s.Middle.Y, s.Size.X, s.Size.Y, yaw }.Select(v => MathF.Round(v, 3)),
                    area = MathF.Round(s.Area, 3), free = float.IsFinite(s.Free) ? MathF.Round(s.Free, 2) : (float?)null
                })
            });
        }
    }
}
