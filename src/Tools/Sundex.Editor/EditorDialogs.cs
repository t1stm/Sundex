using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.FileSelector;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>Modal dialogs hosted over the editor overlay (New Level, Open/Save Folder, Import Model, Confirm Discard).</summary>
internal static class EditorDialogs
{
    public static ModalLayer ShowNewLevelDialog(UIContext ui, Panel root, Action<Level> onCreate)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ => Close();

        var isFixed = false;
        var isFlat = false;
        var isVoid = false;

        var nameInput = new TextInput(ui) { Value = "New level", Width = 220, Height = 26 };
        var seedInput = new NumericInput(ui, 1337) { Min = int.MinValue, Max = int.MaxValue, Step = 1, Width = 120, Height = 26 };
        var minHInput = new NumericInput(ui, Level.MinSculptHeight) { Min = -2000, Max = 4000, Step = 10, Width = 80, Height = 26 };
        var maxHInput = new NumericInput(ui, Level.MaxSculptHeight) { Min = -2000, Max = 8000, Step = 10, Width = 80, Height = 26 };
        var widthInput = new NumericInput(ui, 16) { Min = 1, Max = 128, Step = 1, Width = 80, Height = 26 };
        var depthInput = new NumericInput(ui, 16) { Min = 1, Max = 128, Step = 1, Width = 80, Height = 26 };

        var sizeRow = new FlexPanel(ui) { Direction = LayoutDirection.Horizontal, Gap = 8, Visible = false };
        var outsideBtn = MakeButton(ui, "Outside: Base", "", () => { });
        outsideBtn.OnClick = _ =>
        {
            isVoid = !isVoid;
            outsideBtn.Value = isVoid ? "Outside: Void" : "Outside: Base";
        };
        sizeRow.Children =
        [
            new Label(ui, "Chunks W×D:") { Classes = ["dialog-text"] },
            widthInput,
            depthInput,
            outsideBtn
        ];

        var modeBtn = MakeButton(ui, "Size: Infinite", "", () => { });
        modeBtn.OnClick = _ =>
        {
            isFixed = !isFixed;
            modeBtn.Value = isFixed ? "Size: Fixed" : "Size: Infinite";
            sizeRow.Visible = isFixed;
        };

        var genBtn = MakeButton(ui, "Base: Forest", "", () => { });
        genBtn.OnClick = _ =>
        {
            isFlat = !isFlat;
            genBtn.Value = isFlat ? "Base: Flat" : "Base: Forest";
        };

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Classes = ["dialog"],
            Children =
            [
                new Label(ui, "New Level") { Classes = ["dialog-title"] },
                Row(ui, "Name:", nameInput),
                Row(ui, "Seed:", seedInput),
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    VerticalAlign = Align.Center,
                    Gap = 8,
                    Children =
                    [
                        new Label(ui, "Height m:") { Classes = ["dialog-label"] },
                        minHInput,
                        new Label(ui, "to") { Classes = ["dialog-text"] },
                        maxHInput
                    ]
                },
                new FlexPanel(ui) { Direction = LayoutDirection.Horizontal, Gap = 8, Children = [modeBtn, genBtn] },
                sizeRow,
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    HorizontalAlign = Align.End,
                    Children =
                    [
                        MakeButton(ui, "Cancel", "", Close),
                        MakeButton(ui, "Create", "primary", () =>
                        {
                            var seed = (int)Math.Round(seedInput.Value ?? 1337);
                            var gen = isFlat ? LevelGenerator.Flat : LevelGenerator.Forest;
                            var spawnPos = gen == LevelGenerator.Forest
                                ? new World(seed).SpawnPosition
                                : Vector2.Zero;
                            LevelBounds? bounds = null;
                            if (isFixed)
                            {
                                var w = Math.Clamp((int)Math.Round(widthInput.Value ?? 16), 1, 128);
                                var d = Math.Clamp((int)Math.Round(depthInput.Value ?? 16), 1, 128);
                                var cx = (int)MathF.Floor(spawnPos.X / LevelChunk.Side);
                                var cz = (int)MathF.Floor(spawnPos.Y / LevelChunk.Side);
                                var min = new Vector2i(cx - w / 2, cz - d / 2);
                                bounds = new LevelBounds(min, min + new Vector2i(w, d));
                            }
                            var hMin = (float)(minHInput.Value ?? Level.MinSculptHeight);
                            var hMax = (float)(maxHInput.Value ?? Level.MaxSculptHeight);
                            if (hMax <= hMin + 1f) { hMin = Level.MinSculptHeight; hMax = Level.MaxSculptHeight; }
                            var level = new Level
                            {
                                Name = string.IsNullOrWhiteSpace(nameInput.Value) ? "Untitled" : nameInput.Value.Trim(),
                                Generator = gen,
                                Seed = seed,
                                Bounds = bounds,
                                Outside = isVoid ? LevelOutside.Void : LevelOutside.Base,
                                HeightRange = new LevelHeightRange(hMin, hMax),
                                Spawn = new LevelSpawn(spawnPos)
                            };
                            Close();
                            onCreate(level);
                        })
                    ]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowUnsavedConfirm(UIContext ui, Panel root, string actionLabel, Action onDiscard) =>
        ShowChoice(ui, root, "Unsaved changes", $"You have unsaved changes. Discard them and {actionLabel}?",
            "Discard", onDiscard, danger: true);

    /// <summary>A two-button prompt: Cancel, which runs <paramref name="onCancel" />, and <paramref name="confirmLabel" />.</summary>
    public static ModalLayer ShowChoice(UIContext ui, Panel root, string title, string message, string confirmLabel,
        Action onConfirm, bool danger = false, string cancelLabel = "Cancel", Action? onCancel = null)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ =>
        {
            Close();
            onCancel?.Invoke();
        };

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Classes = ["dialog"],
            Children =
            [
                new Label(ui, title) { Classes = ["dialog-title"] },
                new Label(ui, message) { Classes = ["dialog-text"] },
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    HorizontalAlign = Align.End,
                    Children =
                    [
                        MakeButton(ui, cancelLabel, "", () =>
                        {
                            Close();
                            onCancel?.Invoke();
                        }),
                        danger
                            ? MakeButton(ui, confirmLabel, "danger-btn", () => { Close(); onConfirm(); })
                            : MakeButton(ui, confirmLabel, "primary", () => { Close(); onConfirm(); })
                    ]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    /// <summary>Lists <paramref name="folders" /> to open one of.</summary>
    public static ModalLayer ShowRecentLevels(UIContext ui, Panel root, IReadOnlyList<string> folders, Action<string> onPicked)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ => Close();

        var rows = new List<UIElement>();
        foreach (var folder in folders)
            rows.Add(MakeButton(ui, folder, "", () => { Close(); onPicked(folder); }));
        if (rows.Count == 0)
            rows.Add(new Label(ui, "No recent levels yet.") { Classes = ["dialog-text"] });

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Classes = ["dialog"],
            Children =
            [
                new Label(ui, "Recent levels") { Classes = ["dialog-title"] },
                .. rows,
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    HorizontalAlign = Align.End,
                    Children = [MakeButton(ui, "Close", "", Close)]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    // A file picker in the dialogs' box, recoloured to match them, with its Esc and Enter keys on its buttons.
    private static ModalLayer ShowPicker(UIContext ui, Panel root, FileSelection picker, Action<string> onPicked)
    {
        var modal = new ModalLayer(ui);
        picker.Width = 620;
        picker.Height = 440;
        picker.CloseWith(modal, onPicked);
        KeyChip.Add(picker.CancelButton, "Esc");
        KeyChip.Add(picker.ConfirmButton, "Enter");
        picker.ConfirmButton.SetClass("primary", true);
        picker.ThemeFromHost = true;
        modal.OnDismissRequested = _ => root.RemoveChild(modal);
        modal.Children = [new FlexPanel(ui) { Classes = ["dialog"], Children = [picker] }];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowFolderOpen(UIContext ui, Panel root, string? startDir, Action<string> onPicked)
    {
        var picker = FileSelection.OpenFolder(ui, "Open level", startDir, "Open level folder");
        return ShowPicker(ui, root, picker, onPicked);
    }

    public static ModalLayer ShowFolderSave(UIContext ui, Panel root, string defaultName, string? startDir, Action<string> onPicked)
    {
        var picker = FileSelection.SaveFolder(ui, defaultName, "Save", startDir, "Save level folder");
        return ShowPicker(ui, root, picker, onPicked);
    }

    public static ModalLayer ShowModelOpen(UIContext ui, Panel root, string? startDir, Action<string> onPicked) =>
        ShowFileOpen(ui, root, [".gltf", ".glb"], "Import", startDir, "Import 3D model", onPicked);

    public static ModalLayer ShowFileOpen(
        UIContext ui,
        Panel root,
        string[] extensions,
        string actionLabel,
        string? startDir,
        string title,
        Action<string> onPicked)
    {
        var picker = FileSelection.Open(ui, extensions, actionLabel, startDir, title);
        return ShowPicker(ui, root, picker, onPicked);
    }

    public static ModalLayer ShowFileSave(
        UIContext ui,
        Panel root,
        string defaultName,
        string[] extensions,
        string actionLabel,
        string? startDir,
        string title,
        Action<string> onPicked)
    {
        var picker = new FileSelection(ui, defaultName, extensions.Length > 0 ? extensions[0] : null, actionLabel, startDir, title);
        return ShowPicker(ui, root, picker, onPicked);
    }

    public static ModalLayer ShowTextPrompt(
        UIContext ui,
        Panel root,
        string title,
        string label,
        string defaultValue,
        string confirmLabel,
        Action<string> onConfirm)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ => Close();

        var input = new TextInput(ui) { Value = defaultValue, Width = 240, Height = 26 };
        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Classes = ["dialog"],
            Children =
            [
                new Label(ui, title) { Classes = ["dialog-title"] },
                Row(ui, label, input),
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    HorizontalAlign = Align.End,
                    Children =
                    [
                        MakeButton(ui, "Cancel", "", Close),
                        MakeButton(ui, confirmLabel, "primary", () =>
                        {
                            var text = input.Value.Trim();
                            if (text.Length == 0) return;
                            Close();
                            onConfirm(text);
                        })
                    ]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowLibraryImportsDialog(
        UIContext ui,
        Panel root,
        Level level,
        string? startDir,
        Action onChanged)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ => Close();

        var listCol = new FlexPanel(ui) { Direction = LayoutDirection.Vertical, Gap = 6 };
        void RebuildList()
        {
            var rows = new List<UIElement>();
            if (level.Imports.Count == 0)
            {
                rows.Add(new Label(ui, "No shared libraries imported yet.") { Classes = ["dialog-text"] });
            }
            else
            {
                for (var i = 0; i < level.Imports.Count; i++)
                {
                    var idx = i;
                    var imp = level.Imports[i];
                    var label = imp.Alias is not null ? $"${imp.Alias}  ->  {imp.Path}" : imp.Path;
                    rows.Add(new FlexPanel(ui)
                    {
                        Direction = LayoutDirection.Horizontal,
                        VerticalAlign = Align.Center,
                        Gap = 8,
                        Children =
                        [
                            new Label(ui, label),
                            MakeButton(ui, "Remove", "danger-btn", () =>
                            {
                                level.Imports.RemoveAt(idx);
                                RebuildList();
                                onChanged();
                            })
                        ]
                    });
                }
            }
            listCol.Children = rows;
        }
        RebuildList();

        var aliasInput = new TextInput(ui) { Value = "shared", Width = 140, Height = 26 };

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Classes = ["dialog"],
            Children =
            [
                new Label(ui, "Shared Asset Library Imports") { Classes = ["dialog-title"] },
                listCol,
                Row(ui, "Alias:", aliasInput),
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    Children =
                    [
                        MakeButton(ui, "+ Folder", "primary", () =>
                        {
                            ShowFolderOpen(ui, root, startDir, folder =>
                            {
                                var rel = level.FolderPath is { } lf ? Path.GetRelativePath(lf, folder).Replace('\\', '/') : folder;
                                var alias = aliasInput.Value.Trim();
                                level.Imports.Add(new LevelImport(rel, alias.Length > 0 ? alias : null));
                                RebuildList();
                                onChanged();
                            });
                        }),
                        MakeButton(ui, "+ .snx.lib", "primary", () =>
                        {
                            ShowFileOpen(ui, root, [LevelAssetResolver.PackedLibraryExtension], "Import", startDir,
                                "Select .snx.lib library", file =>
                                {
                                    var rel = level.FolderPath is { } lf ? Path.GetRelativePath(lf, file).Replace('\\', '/') : file;
                                    var alias = aliasInput.Value.Trim();
                                    level.Imports.Add(new LevelImport(rel, alias.Length > 0 ? alias : null));
                                    RebuildList();
                                    onChanged();
                                });
                        }),
                        MakeButton(ui, "Done", "", Close)
                    ]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    private static FlexPanel Row(UIContext ui, string label, UIElement control) => new(ui)
    {
        Direction = LayoutDirection.Horizontal,
        VerticalAlign = Align.Center,
        Gap = 8,
        Children =
        [
            new Label(ui, label) { Classes = ["dialog-label"] },
            control
        ]
    };

    /// <summary>A dialog button. <paramref name="variant" /> is one more style class ("primary", "danger-btn"), or empty.</summary>
    private static Button MakeButton(UIContext ui, string text, string variant, Action onClick) => new(ui, text)
    {
        Classes = variant.Length == 0 ? ["dialog-btn"] : ["dialog-btn", variant],
        OnClick = _ => onClick()
    };
}
