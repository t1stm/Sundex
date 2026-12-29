using System.Globalization;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Panels;
using Sundex.Editor.Mcp;
using Sundex.Editor.Session;
using Sundex.Engine;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Image = SixLabors.ImageSharp.Image;
using SixLabors.ImageSharp;

namespace Sundex.Editor;

/// <summary>
///     A level that several people edit at once over the local network: hosting it, joining it, and showing in the view where
///     the others are. The session itself is in <see cref="SharedLevel" />, <see cref="SessionHost" /> and
///     <see cref="SessionGuest" />. All of it here runs on the main thread, unless it says otherwise.
/// </summary>
public sealed partial class EditorScene
{
    private const float SendSeconds = 0.1f; // between two messages about edits or where the user looks
    private const float StillHereSeconds = 2f;
    private const float ScanSeconds = 2f;
    private const float SessionUiSeconds = 0.5f;
    private const int RingSides = 40;

    private SessionHost? _host;
    private Task? _hostStarting;
    private Task _sessionStopping = Task.CompletedTask;
    private SessionGuest? _guest;
    private SharedLevel? _shared; // while this level is edited with others
    private SessionDiscovery? _discovery;
    private volatile SessionNotice? _notice; // what the network hears of the hosted session
    private bool _opensSharedLevel;
    private bool _asksToOpen;
    private bool _wantsSessionPicture;

    private readonly HashSet<object> _edited = []; // here, and not sent yet
    private readonly Queue<(SessionGuestSeat? From, SessionMessage Message, ReadOnlyMemory<byte> Payload)> _patches = [];
    private readonly Dictionary<int, SessionPersonRow> _people = [];
    private readonly List<SessionFile[]> _earlyFiles = []; // told of before the level
    private readonly SemaphoreSlim _scanning = new(1);
    private readonly Vector3[] _personRing = new Vector3[RingSides];
    private FileStream? _copyLock; // on the folder that the editor keeps the session's level in
    private int _ownId;
    private Task? _scan;
    private volatile bool _filesArrived;
    private bool _sessionUiStale;
    private float _sinceSent, _sinceSaid, _sinceScan, _sinceSessionUi, _sinceNearby;
    private float _addressCopiedFor;
    private byte[] _lastPresence = [];
    private string? _copyFolder; // where this guest's copies go
    private CameraBookmark _followedPersonView;

    /// <summary>Whether this editor is in a session that somebody else hosts.</summary>
    internal bool IsGuest => _guest is not null && _shared is not null;

    private bool InSessionWithOthers => _shared is not null && _people.Count > 1;

    /// <summary>
    ///     Whether the level that's open is the copy of a session that the editor keeps for itself, during the session and
    ///     after it. Saving puts a copy somewhere else.
    /// </summary>
    private bool IsSessionCopy => ActiveLevel.FolderPath is { } folder &&
                                  Path.GetFullPath(folder).StartsWith(Path.GetFullPath(EditorSession.SessionsFolder) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Where Save puts the level without asking, or null.</summary>
    internal string? SaveFolder => IsSessionCopy ? _copyFolder : ActiveLevel.FolderPath;

    private void WireSessionCallbacks()
    {
        _undo.Changed += keys =>
        {
            if (_shared is null) return;
            if (keys is null) Logger.Warning("An edit didn't tell what it changed, so the others in the session don't have it");
            else ShareEdit(keys);
        };
        _state.PersonName.Value = SessionProtocol.Clean(EditorSession.LoadPersonName(), "Somebody");
        _state.OnPersonNameChanged = () => EditorSession.SavePersonName(SessionProtocol.Clean(_state.PersonName.Peek, "Somebody"));
        _state.OnOpenToLan = open =>
        {
            if (open) OpenToLan();
            else if (InSessionWithOthers)
                EditorDialogs.ShowChoice(_ui, _overlay, "End the session?", "The others keep the level as it is now, each on their own.", "End session", EndSession, danger: true,
                    onCancel: () =>
                    {
                        // The switch has moved already.
                        _state.SessionOpen.Value = false;
                        _state.SessionOpen.Value = true;
                    });
            else EndSession();
        };
        _state.OnJoin = Join;
        _state.OnJoinAgain = () => Join(_state.JoinAddress.Peek);
        _state.OnLeaveSession = () =>
        {
            EndSession();
            _state.SessionView.Value = "none";
        };
        _state.OnCopySessionAddress = () =>
        {
            Clipboard.Write(_state.SessionAddress.Peek);
            _state.SessionAddressCopied.Value = true;
            _addressCopiedFor = CopiedSeconds;
        };
        _state.OnLetIn = LetIn;
        _state.OnDecline = seat =>
        {
            SessionHost.Refuse(seat, RefusalReason.Declined);
            ForgetKnock(seat);
        };
        _state.OnRemovePerson = person =>
        {
            if (person.Seat is not { } seat) return;
            SessionHost.Refuse(seat, RefusalReason.Removed);
            PersonLeft(seat, "is out of the session");
        };
        _state.OnFollowPerson = person =>
        {
            if (_state.FollowedPerson.Peek == person)
            {
                StopFollowingPerson();
                return;
            }
            StopFollowing();
            StopWalking();
            _state.FollowedPerson.Value = person;
            _followedPersonView = _editorCamera.Bookmark();
        };
    }

    private void ShowPeopleTab()
    {
        _state.LeftTab.Value = "people";
        _state.ShowScenePanel.Value = true;
    }

    /// <summary>Notes things that were changed here, for the others.</summary>
    internal void ShareEdit(IEnumerable<object> keys)
    {
        if (_shared is null) return;
        foreach (var key in keys)
            if (!IsGuest || key is not LevelPatch.ImportsKey) _edited.Add(key);
    }

    private bool LibrariesAreTheHosts()
    {
        if (!IsGuest) return false;
        ShowToast($"Only {_state.SessionHostName.Peek} can change the level's libraries", ToastSeverity.Warning);
        return true;
    }

    // ---- Hosting ----

    internal void OpenToLan(int port = SessionProtocol.DefaultPort)
    {
        if (_host is not null || _guest is not null) return;
        _state.SessionProblem.Value = ActiveLevel.WorldPartition is not null ? "A level that loads in parts can't be shared."
            : ActiveLevel.ArchivePath is not null ? "A packed level can't be shared. Save it to a folder and open that."
            : "";
        if (_state.SessionProblem.Peek.Length > 0)
        {
            ShowPeopleTab();
            return;
        }
        var host = _host = new SessionHost { Wake = Frame.Wake, Root = _objects.GetAssetsRoot(ActiveLevel) };
        _shared = new SharedLevel(ActiveLevel, _runtime, decides: true);
        _ownId = 0;
        _people[0] = NewPerson(0, _state.PersonName.Peek, null);
        ShowPeople();
        _state.SessionView.Value = "none";
        _state.SessionOpen.Value = true;
        _state.SessionAddress.Value = "";
        _wantsSessionPicture = true;
        var libraries = ActiveLevel.Imports.ToArray();
        _hostStarting = Task.Run(async () =>
        {
            await host.StartAsync(port);
            // Now, so that the first guest doesn't wait for it.
            await ScanAsync(host.Files, host.Root, libraries);
        });
        ShowPeopleTab();
    }

    // On another thread. Two scans at once could each miss what the other finds.
    private async Task<List<SessionFile>> ScanAsync(SessionFiles files, string root, IReadOnlyList<LevelImport> libraries)
    {
        await _scanning.WaitAsync();
        try
        {
            return files.Scan(root, libraries);
        }
        finally
        {
            _scanning.Release();
        }
    }

    private void KeepSessionPicture(byte[] png)
    {
        using var image = Image.Load(png);
        using var jpeg = new MemoryStream();
        image.SaveAsJpeg(jpeg);
        _host!.Picture = jpeg.ToArray();
    }

    private void UpdateHost(SessionHost host)
    {
        if (_hostStarting is { IsFaulted: true, Exception: { } failed })
        {
            Logger.Error(failed.GetBaseException(), "Couldn't open the level to the network");
            EndSession();
            _state.SessionProblem.Value = $"The level couldn't be opened to the network: {failed.GetBaseException().Message}";
            return;
        }
        if (host.Port != 0 && _state.SessionAddress.Peek.Length == 0)
        {
            _state.SessionAddress.Value = $"{SessionDiscovery.OwnAddresses().FirstOrDefault()}:{host.Port}";
            Discovery.Tell();
            Logger.Information("Others can join this level at {Address}", _state.SessionAddress.Peek);
        }
        host.Root = _objects.GetAssetsRoot(ActiveLevel);
        _notice = host.Port == 0 ? null
            : new SessionNotice(host.Session, SessionProtocol.Clean(ActiveLevel.Name, "Untitled", 60), _people[0].Name, _people.Count, host.Port, SessionProtocol.Build);

        while (host.Inbox.TryDequeue(out var item))
        {
            var (seat, message, payload) = item;
            if (message is null)
            {
                ForgetKnock(seat);
                PersonLeft(seat, "left");
                continue;
            }
            switch (message.Kind)
            {
                case SessionKind.Ask when !seat.IsIn && seat.Name.Length == 0:
                    seat.Name = NewName(SessionProtocol.Clean(message.Name, "Somebody"));
                    if (message.Build != SessionProtocol.Build) SessionHost.Refuse(seat, RefusalReason.Version);
                    else if (_people.Count >= SessionProtocol.MostPeople) SessionHost.Refuse(seat, RefusalReason.Full);
                    else
                    {
                        _state.SessionKnocks.Value = [.. _state.SessionKnocks.Peek, seat];
                        ShowToast($"{seat.Name} wants to join. Let them in from the People tab.", durationSeconds: 8f);
                    }
                    break;
                case SessionKind.Patch when seat.IsIn:
                    _patches.Enqueue((seat, message, payload));
                    TakePatches();
                    break;
                case SessionKind.Presence when seat.IsIn && SessionProtocol.Clean(message.Presence) is { } presence:
                    SetPresence(seat.Id, presence);
                    host.Broadcast(new SessionMessage { Kind = SessionKind.Presence, By = seat.Id, Presence = presence }, except: seat);
                    break;
                case SessionKind.Files when seat.IsIn && message.Files is { } files:
                    // Only what has arrived.
                    host.Broadcast(new SessionMessage { Kind = SessionKind.Files, Files = [.. files.Where(host.Files.Has)] }, except: seat);
                    _filesArrived = true;
                    break;
            }
        }
    }

    // Two people with one name couldn't be told apart.
    private string NewName(string name)
    {
        var free = name;
        for (var i = 2; _people.Values.Any(p => p.Name == free) || _state.SessionKnocks.Peek.Any(k => k.Name == free); i++) free = $"{name} {i}";
        return free;
    }

    private void ForgetKnock(SessionGuestSeat seat)
    {
        if (_state.SessionKnocks.Peek.Contains(seat)) _state.SessionKnocks.Value = [.. _state.SessionKnocks.Peek.Where(k => k != seat)];
    }

    private void PersonLeft(SessionGuestSeat seat, string how)
    {
        if (!_people.Remove(seat.Id, out var person)) return;
        Forget(person);
        ShowPeople();
        TellPeople();
        ShowToast($"{person.Name} {how}");
    }

    private void TellPeople() =>
        _host?.Broadcast(new SessionMessage { Kind = SessionKind.People, People = [.. _people.Values.Select(p => new SessionPerson(p.Id, p.Name))] });

    // Gives a guest the level as it is now. From here on they get every change, which wait until they have opened it.
    private void LetIn(SessionGuestSeat seat)
    {
        ForgetKnock(seat);
        if (_host is not { } host) return;
        if (_people.Count >= SessionProtocol.MostPeople)
        {
            SessionHost.Refuse(seat, RefusalReason.Full);
            return;
        }
        SendEdits();
        LevelFile.LevelSnapshot snapshot;
        try
        {
            snapshot = LevelFile.Capture(ActiveLevel);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            SessionHost.Refuse(seat, RefusalReason.Failed);
            MessageDialog.Show(_ui, _overlay, "Couldn't share the level", ex.Message);
            return;
        }
        snapshot.ChangeImportPaths(SessionFiles.PathOf);
        SessionHost.Admit(seat);
        _people[seat.Id] = NewPerson(seat.Id, seat.Name, seat);
        _people[seat.Id].Doing.Value = "Getting the level";
        ShowPeople();
        TellPeople();

        var (root, libraries, level) = (host.Root, ActiveLevel.Imports.ToArray(), new SessionMessage
        {
            Kind = SessionKind.Level, By = seat.Id, Token = seat.Token, Level = ActiveLevel.Id, Title = SessionProtocol.Clean(ActiveLevel.Name, "Untitled", 60), Name = _people[0].Name
        });
        var logger = Logger;
        _ = Task.Run(async () =>
        {
            try
            {
                var folder = Directory.CreateTempSubdirectory("sundex-session-").FullName;
                snapshot.WriteTo(folder);
                var changed = await ScanAsync(host.Files, root, libraries);
                if (changed.Count > 0) host.Broadcast(new SessionMessage { Kind = SessionKind.Files, Files = [.. changed] }, except: seat);
                var own = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'));
                level.Files = [.. host.Files.All, .. own.Select(f => SessionFiles.Describe(f.Value, f.Key))];
                host.GiveLevel(seat, folder, own, level);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.Error(ex, "Couldn't give the level to a guest");
                SessionHost.Refuse(seat, RefusalReason.Failed);
            }
        });
    }

    // ---- Being a guest ----

    /// <summary>Asks to join the session at an address.</summary>
    internal void Join(string text)
    {
        ShowPeopleTab();
        _state.SessionProblem.Value = "";
        if (SessionGuest.Parse(text) is not { } address)
        {
            _state.SessionProblem.Value = "That isn't an address. It looks like 192.168.1.20:7430.";
            return;
        }
        if (_host is not null)
        {
            _state.SessionProblem.Value = "Close your own level to the network first.";
            return;
        }
        EndSession();
        _state.JoinAddress.Value = address;
        _state.SessionHostName.Value = _state.NearbySessions.Peek.FirstOrDefault(n => n.Address == address)?.Host ?? address;
        _state.SessionTitle.Value = "";
        _state.SessionView.Value = "asking";
        var guest = _guest = new SessionGuest(address) { Wake = Frame.Wake };
        var name = SessionProtocol.Clean(_state.PersonName.Peek, "Somebody");
        _ = Task.Run(() => guest.RunAsync(name));
    }

    private void UpdateGuest(SessionGuest guest)
    {
        while (_guest == guest && guest.Inbox.TryDequeue(out var item))
        {
            var (message, payload, problem) = item;
            if (message is null)
            {
                ConnectionLost(problem ?? $"{_state.SessionHostName.Peek}'s editor is gone.");
                return;
            }
            switch (message.Kind)
            {
                case SessionKind.Refuse:
                    Refused(message.Reason ?? "");
                    return;
                case SessionKind.Level when guest.Token.Length == 0 && message is { Token: { } token, Level: { } id, Files: { } files }:
                    guest.Token = token;
                    try
                    {
                        guest.Root = TakeCacheFolder(id.ToString("N"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ConnectionLost($"There's no place for the level: {ex.Message}");
                        return;
                    }
                    _ownId = message.By;
                    _state.SessionHostName.Value = SessionProtocol.Clean(message.Name, "Somebody");
                    _state.SessionTitle.Value = SessionProtocol.Clean(message.Title, "Untitled", 60);
                    _state.SessionView.Value = "getting";
                    var keepOthers = ActiveLevel.FolderPath == guest.Root;
                    var early = _earlyFiles.ToArray();
                    _earlyFiles.Clear();
                    _scan = Task.Run(async () =>
                    {
                        await guest.GetLevelAsync(files, keepOthers);
                        foreach (var some in early) await guest.GetAsync(some);
                        Frame.Wake?.Invoke();
                    });
                    _asksToOpen = true;
                    break;
                case SessionKind.Patch:
                    _patches.Enqueue((null, message, payload));
                    TakePatches();
                    break;
                case SessionKind.People when message.People is { Length: <= SessionProtocol.MostPeople } people:
                    PeopleAre(people);
                    break;
                case SessionKind.Presence when SessionProtocol.Clean(message.Presence) is { } presence:
                    SetPresence(message.By, presence);
                    break;
                case SessionKind.Files when message.Files is { } tooEarly && guest.Token.Length == 0:
                    _earlyFiles.Add(tooEarly);
                    break;
                case SessionKind.Files when message.Files is { } changed:
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await guest.GetAsync(changed);
                            _filesArrived = true;
                            Frame.Wake?.Invoke();
                        }
                        catch (Exception ex) when (IsTransferProblem(ex))
                        {
                            if (!guest.HasLeft) Logger.Warning(ex, "Couldn't get files of the session");
                        }
                    });
                    break;
            }
        }
        if (_guest != guest || !_asksToOpen) return;

        _state.SessionProgress.Value = guest.AllBytes == 0 ? 0f : Math.Clamp(guest.Bytes / (float)guest.AllBytes, 0f, 1f);
        _state.SessionProgressText.Value = guest.AllBytes == 0 ? "" : $"{Megabytes(guest.Bytes)} of {Megabytes(guest.AllBytes)}";
        if (_scan is not { IsCompleted: true } getting) return;
        _asksToOpen = false;
        if (getting.Exception?.GetBaseException() is { } failed)
        {
            Logger.Error(failed, "Couldn't get the level of the session");
            ConnectionLost(IsTransferProblem(failed) ? $"The level didn't come: {failed.Message}" : "The level didn't come.");
            return;
        }
        if (_undo.IsDirty)
            EditorDialogs.ShowChoice(_ui, _overlay, "Unsaved changes", $"The session's level is here. Discard your unsaved changes to '{ActiveLevel.Name}' and open it?",
                "Discard", () => OpenSharedLevel(guest), danger: true, onCancel: () =>
                {
                    if (_guest == guest) _state.OnLeaveSession?.Invoke();
                });
        else OpenSharedLevel(guest);
    }

    // Where to keep the level of a session. Two editors on one computer can be in the same session, each with its own folder.
    private string TakeCacheFolder(string name)
    {
        Directory.CreateDirectory(EditorSession.SessionsFolder);
        for (var i = 1;; i++)
        {
            var folder = Path.Combine(EditorSession.SessionsFolder, i == 1 ? name : $"{name}-{i}");
            if (_copyLock?.Name == folder + ".lock") return folder;
            try
            {
                var taken = new FileStream(folder + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // The level that's open may be in the old folder until this one opens. Only this editor would clean it up.
                _copyLock?.Dispose();
                _copyLock = taken;
                return folder;
            }
            catch (IOException) when (i < SessionProtocol.MostPeople)
            {
                // Another editor has it.
            }
        }
    }

    private static string Megabytes(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):F1} GB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes >> 20} MB");

    private static bool IsTransferProblem(Exception ex) => ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException;

    private void OpenSharedLevel(SessionGuest guest)
    {
        // They may have gone while the user was asked.
        if (_guest != guest) return;
        try
        {
            var level = LevelFile.Load(guest.Root);
            _opensSharedLevel = true;
            SwitchLevel(level);
            _shared = new SharedLevel(level, _runtime, decides: false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Logger.Error(ex, "Couldn't open the level of the session");
            ConnectionLost($"The level couldn't be opened: {ex.Message}");
            return;
        }
        finally
        {
            _opensSharedLevel = false;
        }
        _copyFolder = null;
        _state.SessionView.Value = "inside";
        ShowPeople();
        TakePatches();
    }

    private void Refused(string reason)
    {
        var host = _state.SessionHostName.Peek;
        switch (reason)
        {
            case RefusalReason.Version:
                EndSession();
                _state.SessionView.Value = "version";
                break;
            case RefusalReason.Declined:
                ConnectionLost($"{host} didn't let you in.");
                break;
            case RefusalReason.Full:
                ConnectionLost($"{host}'s session is full.");
                break;
            case RefusalReason.Removed:
                ConnectionLost($"{host} took you out of the session.");
                break;
            case RefusalReason.Closed:
                ConnectionLost($"{host} ended the session.");
                break;
            default:
                ConnectionLost($"{host}'s editor couldn't go on with you.");
                break;
        }
    }

    // A guest that was in keeps the level. Before that there's nothing to keep.
    private void ConnectionLost(string why)
    {
        var wasInside = _shared is not null;
        EndSession();
        _state.SessionView.Value = wasInside ? "lost" : "none";
        _state.SessionProblem.Value = why;
        if (wasInside) ShowToast(why, ToastSeverity.Warning);
    }

    private void PeopleAre(SessionPerson[] people)
    {
        foreach (var gone in _people.Values.Where(p => !people.Any(n => n.Id == p.Id)).ToArray())
        {
            _people.Remove(gone.Id);
            Forget(gone);
        }
        foreach (var person in people)
            if (!_people.ContainsKey(person.Id)) _people[person.Id] = NewPerson(person.Id, SessionProtocol.Clean(person.Name, "Somebody"), null);
        ShowPeople();
    }

    // ---- Saving a guest's copy ----

    // Nothing here tells the host anything: there's no message that could make them save.
    private void SaveSessionCopy(bool askWhere = false)
    {
        if (_copyFolder is { } folder && !askWhere)
        {
            SaveTo(folder);
            return;
        }
        EditorDialogs.ShowFolderSave(_ui, _overlay, SanitizeFolderName(ActiveLevel.Name),
            _copyFolder is { } last ? Path.GetDirectoryName(last) : Environment.CurrentDirectory, SaveTo);

        void SaveTo(string to)
        {
            if (!IsOutsideSessions(to))
            {
                MessageDialog.Show(_ui, _overlay, "Save failed", "The editor keeps the levels of sessions there. Save to another folder.");
                return;
            }
            // Out of the session it becomes a level like any other, which goes on in its new folder.
            if (!IsGuest)
            {
                SaveToFolder(to);
                return;
            }
            LevelFile.LevelSnapshot snapshot;
            try
            {
                snapshot = LevelFile.Capture(ActiveLevel);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                MessageDialog.Show(_ui, _overlay, "Save failed", ex.Message);
                return;
            }
            _copyFolder = to;
            _undo.MarkSaved();
            SyncUndoAndChunksUi();
            var from = ActiveLevel.FolderPath!;
            // A level can have gigabytes of assets, and the others go on editing meanwhile.
            _ = Task.Run(() =>
            {
                try
                {
                    WriteCopy(snapshot, from, to);
                    _objects.OnMainThread(() => ShowToast($"Saved a copy to {Path.GetFileName(Path.TrimEndingDirectorySeparator(to))}", ToastSeverity.Success));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Logger.Error(ex, "Couldn't save a copy to '{Path}'", to);
                    _objects.OnMainThread(() =>
                    {
                        _undo.MarkUnsaved();
                        SyncUndoAndChunksUi();
                        MessageDialog.Show(_ui, _overlay, "Save failed", ex.Message);
                    });
                }
            });
        }
    }

    private static bool IsOutsideSessions(string folder) =>
        !(Path.GetFullPath(folder) + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(EditorSession.SessionsFolder) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static void WriteCopy(LevelFile.LevelSnapshot snapshot, string from, string to)
    {
        Directory.CreateDirectory(to);
        ObjectManager.CopyAssets(from, to);
        snapshot.WriteTo(to);
        EditorSession.AddRecent(to);
    }

    // As saving does, but the level stays the session's.
    private void WriteSessionCopy(string folder)
    {
        if (!IsOutsideSessions(folder)) throw new InvalidOperationException("The editor keeps the levels of sessions there. Save to another folder.");
        WriteCopy(LevelFile.Capture(ActiveLevel), ActiveLevel.FolderPath!, folder);
        _copyFolder = folder;
        _undo.MarkSaved();
    }

    // ---- Both ----

    private SessionDiscovery Discovery => _discovery ??= new SessionDiscovery { Notice = () => _notice };

    private void UpdateSession(float dt)
    {
        if (_state.LeftTab.Peek == "people" && _state.ShowScenePanel.Peek) UpdateNearby(dt);
        if (_addressCopiedFor > 0f && (_addressCopiedFor -= dt) <= 0f) _state.SessionAddressCopied.Value = false;
        if (_host is { } host) UpdateHost(host);
        else if (_guest is { } guest) UpdateGuest(guest);
        if (_shared is null) return;

        TakePatches();
        _sinceSent += dt;
        _sinceSaid += dt;
        if (_sinceSent >= SendSeconds)
        {
            _sinceSent = 0f;
            // Edits first: an object that was let go shouldn't jump back in between.
            SendEdits();
            SendPresence();
        }
        ShareNewFiles(dt);

        _sinceSessionUi += dt;
        if (_sinceSessionUi < SessionUiSeconds || InHand) return;
        if (_filesArrived)
        {
            _filesArrived = false;
            _sessionUiStale = true;
            _runtime.RetryMissingAssets();
        }
        if (!_sessionUiStale) return;
        _sinceSessionUi = 0f;
        _sessionUiStale = false;
        ShowAgentsEdits();
        _state.SyncEnvironmentFromLevel(ActiveLevel, _runtime.DayNight);
        _state.SyncHeightRangeFromLevel(ActiveLevel);
    }

    // What others changed waits while the user drags or paints: it would end up inside that.
    // ponytail: all of it waits, not only what's about the same things. Hold back by key if long strokes turn out to matter.
    private bool InHand => _lmbStrokeActive || _dragStart is not null || _lastPointer.IsButtonDown(MouseButton.Left);

    private void TakePatches()
    {
        if (_shared is not { } shared || InHand) return;
        while (_shared == shared && _patches.TryDequeue(out var item))
        {
            // First, so that an edit from here isn't taken for the state before it.
            SendEdits();
            var (from, message, payload) = item;
            LevelPatch patch;
            try
            {
                patch = LevelPatch.FromBytes(payload);
                if (from is null) shared.Follow(patch, message.By == _ownId ? message.Id : 0);
            }
            catch (InvalidDataException ex)
            {
                Logger.Error(ex, "A change of the session couldn't be used");
                if (from is null) ConnectionLost("Your level and the host's don't match any more. Join again to go on.");
                else SessionHost.Refuse(from, RefusalReason.Failed);
                continue;
            }
            _sessionUiStale = true;
            if (from is null)
            {
                if (message.By != _ownId) _undo.NoteOthers(patch.Keys, _people.GetValueOrDefault(message.By)?.Name ?? "Somebody");
                else if (message.Reason is { } refusal) ShowToast($"Your last change was taken back: {SessionProtocol.Clean(refusal, "", 200)}", ToastSeverity.Warning, 6f);
                continue;
            }
            var answer = shared.Take(patch, out var refused);
            if (refused is not null) Logger.Warning("A change by {Name} was refused: {Reason}", from.Name, refused);
            else _undo.NoteOthers(answer.Keys, from.Name);
            answer.ChangeImportPaths(SessionFiles.PathOf);
            var bytes = answer.ToBytes();
            _host!.Broadcast(new SessionMessage { Kind = SessionKind.Patch, By = from.Id }, bytes, except: from);
            from.Link.Send(new SessionMessage { Kind = SessionKind.Patch, By = from.Id, Id = message.Id, Reason = refused }, bytes);
        }
    }

    private void SendEdits()
    {
        if (_shared is not { } shared || _edited.Count == 0) return;
        if (_host is not null && _people.Count == 1)
        {
            // Nobody to tell. Whoever comes gets the level as it is then.
            _edited.Clear();
            return;
        }
        var (id, patch) = shared.Read(_edited);
        _edited.Clear();
        if (_host is not null) patch.ChangeImportPaths(SessionFiles.PathOf);
        var message = new SessionMessage { Kind = SessionKind.Patch, By = _ownId, Id = id };
        if (_host is not null) _host.Broadcast(message, patch.ToBytes());
        else _guest?.Send(message, patch.ToBytes());
    }

    private void ShareNewFiles(float dt)
    {
        _sinceScan += dt;
        if (_sinceScan < ScanSeconds || _scan is { IsCompleted: false } || _host is not null && _hostStarting is not { IsCompletedSuccessfully: true }) return;
        _sinceScan = 0f;
        var (host, guest, root, libraries, logger) = (_host, _guest, _objects.GetAssetsRoot(ActiveLevel), _host is null ? [] : ActiveLevel.Imports.ToArray(), Logger);
        _scan = Task.Run(async () =>
        {
            try
            {
                var changed = await ScanAsync(host?.Files ?? guest!.Files, root, libraries);
                if (changed.Count == 0) return;
                if (host is not null) host.Broadcast(new SessionMessage { Kind = SessionKind.Files, Files = [.. changed] });
                else await guest!.SendFilesAsync(changed);
            }
            catch (Exception ex) when (IsTransferProblem(ex))
            {
                if (guest?.HasLeft != true) logger.Warning(ex, "Couldn't share new files with the session");
            }
        });
    }

    /// <summary>Ends the session, or stops joining one. The level stays open.</summary>
    private void EndSession()
    {
        var (host, guest) = (_host, _guest);
        if (host is null && guest is null) return;
        SendEdits();
        if (IsGuest && _copyFolder is null)
        {
            // The user has no copy of their own yet, so closing asks and the autosave keeps it.
            _undo.MarkUnsaved();
            SyncUndoAndChunksUi();
        }
        (_host, _guest, _shared, _hostStarting, _notice) = (null, null, null, null, null);
        (_asksToOpen, _wantsSessionPicture, _filesArrived) = (false, false, false);
        _edited.Clear();
        _earlyFiles.Clear();
        _patches.Clear();
        foreach (var person in _people.Values) Forget(person);
        _people.Clear();
        ShowPeople();
        _state.SessionKnocks.Value = [];
        _state.SessionOpen.Value = false;
        _state.SessionView.Value = "none";
        _state.SessionProblem.Value = "";
        guest?.Leave();
        if (host is null) return;
        _discovery?.Dispose();
        _discovery = null;
        // Not here: it waits for the guests to hear of it.
        _sessionStopping = Task.Run(host.StopAsync);
    }

    private void ShutDownSession()
    {
        EndSession();
        _sessionStopping.Wait(TimeSpan.FromSeconds(3));
        _discovery?.Dispose();
        _copyLock?.Dispose();
        foreach (var nearby in _state.NearbySessions.Peek) DeletePicture(nearby.Picture.Peek);
    }

    // ---- The People tab ----

    private void UpdateNearby(float dt)
    {
        if (_host is not null || _state.SessionView.Peek is not ("none" or "lost")) return;
        _sinceNearby += dt;
        if (_sinceNearby < SessionUiSeconds) return;
        _sinceNearby = 0f;
        Discovery.Listen();
        var before = _state.NearbySessions.Peek;
        var now = new List<NearbySession>();
        foreach (var found in Discovery.Found)
        {
            var nearby = before.FirstOrDefault(n => n.Id == found.Notice.Session && n.Address == found.Address);
            if (nearby is null)
            {
                nearby = new NearbySession(found.Notice.Session, found.Address, found.Notice.Host);
                GetPicture(nearby);
            }
            nearby.Title.Value = found.Notice.Title;
            nearby.Who.Value = found.Notice.People <= 1 ? found.Notice.Host : found.Notice.People == 2 ? $"{found.Notice.Host} and 1 more" : $"{found.Notice.Host} and {found.Notice.People - 1} more";
            now.Add(nearby);
        }
        foreach (var gone in before.Except(now)) DeletePicture(gone.Picture.Peek);
        if (!now.SequenceEqual(before)) _state.NearbySessions.Value = now;
    }

    private void GetPicture(NearbySession nearby)
    {
        var folder = _agentPictureFolder.Value;
        _ = Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 1 << 20 };
                var bytes = await http.GetByteArrayAsync($"http://{nearby.Address}/picture");
                var file = Path.Combine(folder, $"nearby-{Guid.NewGuid():N}.jpg");
                await File.WriteAllBytesAsync(file, bytes);
                _objects.OnMainThread(() => nearby.Picture.Value = file);
            }
            catch (Exception ex) when (IsTransferProblem(ex))
            {
                // The card shows an icon instead.
            }
        });
    }

    private SessionPersonRow NewPerson(int id, string name, SessionGuestSeat? seat)
    {
        var color = Array.Find(AgentActivity.Colors, c => !_people.Values.Any(p => p.Color == c));
        return new SessionPersonRow(id, name, color == default ? AgentActivity.Colors[^1] : color, seat);
    }

    private void ShowPeople()
    {
        foreach (var person in _people.Values) person.IsYou.Value = person.Id == _ownId;
        _state.SessionPeople.Value = [.. _people.Values.OrderByDescending(p => p.Id == _ownId).ThenBy(p => p.Id)];
    }

    // ---- Where the others are ----

    private void SendPresence()
    {
        if (_host is not null && _people.Count == 1) return;
        var view = _walk is null ? _editorCamera.Bookmark() : new CameraBookmark(_camera.Position, MathF.Atan2(_camera.Front.Z, _camera.Front.X), MathF.Asin(Math.Clamp(_camera.Front.Y, -1f, 1f)), false);
        var paints = _hasCursorHit && _walk is null && _state.Tool.Peek is EditorTool.Sculpt or EditorTool.Paint or EditorTool.Scatter;
        var presence = new SessionPresence
        {
            View = [view.Position.X, view.Position.Y, view.Position.Z, view.Yaw, view.Pitch], TopDown = view.TopDown,
            Doing = WhatTheUserDoes(), Spectates = _walk is null && _state.FollowedPerson.Peek is not null,
            Selected = _selection.Count > 0 ? [.. _selection.Take(SessionProtocol.MostThings)] : null,
            Brush = paints && _hasCursorHit ? [_cursorHit.X, _cursorHit.Z, (float)_state.BrushRadius.Peek] : null,
            Drags = _dragStart is null ? null : [.. _dragStart.Take(SessionProtocol.MostThings).Select(o => _runtime.FindObject(o.Id)?.Data).OfType<LevelObject>().Select(DragOf)]
        };
        if (_people.TryGetValue(_ownId, out var own)) own.Doing.Value = presence.Doing.Length > 0 ? presence.Doing : "Looking around";
        // Only what's new, and now and then to say that they are still here.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(presence, SessionProtocol.Json);
        if (_sinceSaid < StillHereSeconds && bytes.AsSpan().SequenceEqual(_lastPresence)) return;
        _sinceSaid = 0f;
        _lastPresence = bytes;
        var message = new SessionMessage { Kind = SessionKind.Presence, By = _ownId, Presence = presence };
        if (_host is not null) _host.Broadcast(message);
        else _guest?.Send(message);

        static SessionDrag DragOf(LevelObject o) => new(o.Id, [o.Position.X, o.Position.Y, o.Position.Z, o.Rotation.X, o.Rotation.Y, o.Rotation.Z, o.Scale.X, o.Scale.Y, o.Scale.Z]);
    }

    private string WhatTheUserDoes()
    {
        if (_dragStart is { Count: > 0 } drag) return drag.Count == 1 ? $"Moving {drag[0].Name}" : $"Moving {drag.Count} objects";
        if (_lmbStrokeActive) return _state.Tool.Peek == EditorTool.Paint ? "Painting" : "Sculpting";
        if (_scatterStrokeActive) return "Scattering";
        if (_draggingSpline || _draggingRoadDetail) return ActiveSpline() is { } spline ? $"Shaping {spline.Name}" : "Shaping a spline";
        if (_walk is not null) return "Walking";
        if (_state.FollowedPerson.Peek is { } followed) return $"Spectating {followed.Name}";
        return _selection.Count == 0 ? "" : _selection.Count == 1 ? ActiveObject?.Name ?? "" : $"{_selection.Count} objects";
    }

    private void SetPresence(int id, SessionPresence presence)
    {
        if (id == _ownId || !_people.TryGetValue(id, out var person)) return;
        person.Presence = presence;
        person.Doing.Value = presence.Doing.Length > 0 ? presence.Doing : "Looking around";
        if (_shared is null) return;
        var held = new HashSet<Guid>();
        foreach (var drag in presence.Drags ?? [])
        {
            // The user's own hand comes first.
            if (_runtime.FindObject(drag.Id)?.Data is not { } obj || _dragStart?.Exists(o => o.Id == drag.Id) == true) continue;
            held.Add(drag.Id);
            var at = drag.At;
            _runtime.PreviewObject(drag.Id, (obj with { Position = new Vector3(at[0], at[1], at[2]), Rotation = new Vector3(at[3], at[4], at[5]), Scale = new Vector3(at[6], at[7], at[8]) }).BuildWorldMatrix());
        }
        PutBack(person, held);
    }

    // Draws what somebody let go of where the level has it.
    private void PutBack(SessionPersonRow person, HashSet<Guid> held)
    {
        foreach (var let in person.Holds)
            if (!held.Contains(let) && _dragStart?.Exists(o => o.Id == let) != true) _runtime.PreviewObject(let, null);
        person.Holds = held;
    }

    // Whether somebody else has the object in their hand.
    private bool IsHeldByOthers(Guid id)
    {
        foreach (var person in _people.Values)
            if (person.Holds.Contains(id)) return true;
        return false;
    }

    private void Forget(SessionPersonRow person)
    {
        PutBack(person, []);
        if (_state.FollowedPerson.Peek == person) StopFollowingPerson();
        if (person.Label is { } label) (label.Mark.Parent as Panel)?.RemoveChild(label.Mark);
        person.Label = null;
    }

    private void ForgetSessionLabels()
    {
        foreach (var person in _people.Values) person.Label = null;
    }

    private void StopFollowingPerson() => _state.FollowedPerson.Value = null;

    // After the user's own moves, so that any of them ends it.
    private void FollowPerson(float dt)
    {
        if (_state.FollowedPerson.Peek is not { } person) return;
        if (_editorCamera.Bookmark() != _followedPersonView)
        {
            StopFollowingPerson();
            return;
        }
        if (person.Presence is not { } presence) return;
        var view = presence.View;
        var now = _editorCamera.Bookmark();
        var there = new Vector3(view[0], view[1], view[2]);
        // They tell ten times a second. In between the camera glides, but not across the whole level.
        var step = (there - now.Position).LengthSquared > 200f * 200f || now.TopDown != presence.TopDown ? 1f : 1f - MathF.Exp(-12f * dt);
        var turn = MathF.IEEERemainder(view[3] - now.Yaw, MathF.Tau);
        _editorCamera.Restore(new CameraBookmark(Vector3.Lerp(now.Position, there, step), now.Yaw + turn * step, MathHelper.Lerp(now.Pitch, view[4], step), presence.TopDown));
        _followedPersonView = _editorCamera.Bookmark();
    }

    private IEnumerable<SessionPersonRow> ShownPeople() =>
        _walk is null && _shared is not null ? _people.Values.Where(p => p.Id != _ownId && p.Presence is not null && p != _state.FollowedPerson.Peek) : [];

    private void DrawPeople()
    {
        foreach (var person in ShownPeople())
        {
            var presence = person.Presence!;
            foreach (var id in presence.Selected ?? [])
                if (_runtime.FindObject(id) is { Asset: { } asset } live) DrawCornerBrackets(live.WorldMatrix, asset.BoundsMin, asset.BoundsMax, person.Color);
            if (presence.Brush is [var x, var z, var radius])
            {
                for (var i = 0; i < RingSides; i++)
                {
                    var (sin, cos) = MathF.SinCos(i * MathF.Tau / RingSides);
                    var (px, pz) = (x + cos * radius, z + sin * radius);
                    _personRing[i] = new Vector3(px, _runtime.World.HeightNow(px, pz, float.MinValue) + 0.2f, pz);
                }
                _debug.Polyline(_personRing, person.Color, closed: true, DebugDepth.OnTop, 2.5f);
            }
            if (presence.Spectates) continue;
            var view = presence.View;
            var camera = person.Camera;
            camera.Position = new Vector3(view[0], view[1], view[2]);
            var (sinYaw, cosYaw) = MathF.SinCos(view[3]);
            var (sinPitch, cosPitch) = MathF.SinCos(view[4]);
            camera.Front = presence.TopDown ? -Vector3.UnitY : new Vector3(cosPitch * cosYaw, sinPitch, cosPitch * sinYaw);
            camera.Up = presence.TopDown ? new Vector3(cosYaw, 0f, sinYaw) : Vector3.UnitY;
            DrawAgentCamera(camera, person.Color);
        }
    }

    // A name over what somebody has in their hand, else over their camera, which has no mark while they spectate.
    private void PlacePersonLabels()
    {
        foreach (var person in _people.Values)
            if (person.Label is { } old) old.Mark.Visible = false;
        foreach (var person in ShownPeople())
        {
            var presence = person.Presence!;
            if (person.Label is not { } label)
            {
                if (FindById(_overlay, "agent-labels") is not Panel layer) return;
                person.Label = label = NewAgentLabel(person.Name, person.Color);
                layer.AddChild(label.Mark);
            }
            Vector3 top;
            if (presence.Brush is [var x, var z, _]) top = new Vector3(x, _runtime.World.HeightNow(x, z, float.MinValue) + 0.5f, z);
            else if (presence.Selected is [.., var last] && _runtime.FindObject(last) is { Asset: { } asset } live)
                top = Vector3.TransformPosition(new Vector3((asset.BoundsMin.X + asset.BoundsMax.X) * 0.5f, asset.BoundsMax.Y, (asset.BoundsMin.Z + asset.BoundsMax.Z) * 0.5f), live.WorldMatrix);
            else if (presence.Spectates) continue;
            else top = new Vector3(presence.View[0], presence.View[1], presence.View[2]);
            if (EditorCamera.Project(top, Runtime.ClientSize, _camera) is not { } point) continue;
            label.Mark.Visible = true;
            if (!label.Word.Value.SequenceEqual(presence.Doing)) label.Word.Value = presence.Doing;
            label.Mark.TranslateX = MathF.Round(point.X) - 8f;
            label.Mark.TranslateY = MathF.Round(point.Y) - label.Mark.Computed.Height;
        }
    }
}
