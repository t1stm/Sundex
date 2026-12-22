using OpenTK.Mathematics;
using Sundex.Components.Panels;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Named views saved in the level: the Bookmarks tab's list and search, jumping to one, and adding, renaming, moving and deleting them.
public sealed partial class EditorScene
{
    private void WireBookmarkCallbacks()
    {
        _state.OnBookmarkFilterChanged = SyncBookmarksUi;
        _state.OnGoToBookmark = GoToBookmark;
        _state.OnAddBookmark = AddBookmark;
        _state.OnBookmarkMenu = id =>
        {
            if (ActiveLevel.Bookmarks.Find(b => b.Id == id) is not { } bookmark) return;
            ContextMenu.ShowAt(_ui, _overlay, _lastPointer.X, _lastPointer.Y,
            [
                Item("Go to", () => GoToBookmark(id)),
                Item("Rename…", () => EditorDialogs.ShowTextPrompt(_ui, _overlay, "Rename bookmark", "Name", bookmark.Name, "Rename",
                    name => EditBookmark(bookmark, bookmark with { Name = name }))),
                Item("Move to this view", () => EditBookmark(bookmark, AtCamera(bookmark))),
                MenuItemSpec.Separator,
                Item("Delete", () => EditBookmark(bookmark, null))
            ]);
        };
    }

    private void SyncBookmarksUi()
    {
        var bookmarks = ActiveLevel.Bookmarks;
        var filter = _state.BookmarkFilter.Peek.Trim();
        var rows = new List<BookmarkRow>(bookmarks.Count);
        foreach (var b in bookmarks)
            if (b.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || b.Kind.Contains(filter, StringComparison.OrdinalIgnoreCase))
                rows.Add(new BookmarkRow(b.Id, b.Name, b.Kind));
        _state.BookmarkRows.Value = rows;
    }

    private void GoToBookmark(Guid id)
    {
        if (ActiveLevel.Bookmarks.Find(b => b.Id == id) is not { } bookmark) return;
        StopWalking();
        _editorCamera.Restore(new CameraBookmark(bookmark.Position,
            MathHelper.DegreesToRadians(bookmark.Yaw), MathHelper.DegreesToRadians(bookmark.Pitch), TopDown: false));
        ShowHud(bookmark.Name);
    }

    private void AddBookmark() =>
        EditorDialogs.ShowTextPrompt(_ui, _overlay, "Bookmark this view", "Name", $"Bookmark {ActiveLevel.Bookmarks.Count + 1}", "Add",
            name => EditBookmark(null, AtCamera(new LevelBookmark { Name = name })));

    // ponytail: from the top-down view it keeps the place and height, and looks ahead.
    private LevelBookmark AtCamera(LevelBookmark bookmark) =>
        bookmark with
        {
            Position = _editorCamera.Position,
            Yaw = MathHelper.RadiansToDegrees(_editorCamera.Yaw), Pitch = MathHelper.RadiansToDegrees(_editorCamera.Pitch)
        };

    private void EditBookmark(LevelBookmark? before, LevelBookmark? after)
    {
        var command = new BookmarkEditCommand(ActiveLevel, before, after, () =>
        {
            SyncBookmarksUi();
            SyncUndoAndChunksUi();
        });
        _undo.Push(command);
        command.Redo();
    }
}
