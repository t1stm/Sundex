using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.FileSelector;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Style.DSL.Abstract.Values;

namespace Sundex.Editor;

/// <summary>Modal dialogs hosted over the editor overlay (New Level, Open/Save Folder, Import Model, Confirm Discard).</summary>
internal static class EditorDialogs
{
    private static readonly Vector4 CardFill = new ColorValue("#161b26").Vector;
    private static readonly Vector4 AccentFill = new ColorValue("#4c6bcc").Vector;
    private static readonly Vector4 AccentHover = new ColorValue("#6482de").Vector;
    private static readonly Vector4 NeutralFill = new ColorValue("#252d3d").Vector;
    private static readonly Vector4 NeutralHover = new ColorValue("#323d52").Vector;
    private static readonly Vector4 DangerFill = new ColorValue("#b84242").Vector;
    private static readonly Vector4 DimText = new ColorValue("#98a3ad").Vector;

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
        var widthInput = new NumericInput(ui, 16) { Min = 1, Max = 128, Step = 1, Width = 80, Height = 26 };
        var depthInput = new NumericInput(ui, 16) { Min = 1, Max = 128, Step = 1, Width = 80, Height = 26 };

        var sizeRow = new FlexPanel(ui) { Direction = LayoutDirection.Horizontal, Gap = 8, Visible = false };
        var outsideBtn = MakeButton(ui, "Outside: Base", NeutralFill, NeutralHover, () => { });
        outsideBtn.OnClick = _ =>
        {
            isVoid = !isVoid;
            outsideBtn.Value = isVoid ? "Outside: Void" : "Outside: Base";
        };
        sizeRow.Children =
        [
            new Label(ui, "Chunks W×D:") { FontSizePx = 13f, Color = DimText },
            widthInput,
            depthInput,
            outsideBtn
        ];

        var modeBtn = MakeButton(ui, "Size: Infinite", NeutralFill, NeutralHover, () => { });
        modeBtn.OnClick = _ =>
        {
            isFixed = !isFixed;
            modeBtn.Value = isFixed ? "Size: Fixed" : "Size: Infinite";
            sizeRow.Visible = isFixed;
        };

        var genBtn = MakeButton(ui, "Base: Forest", NeutralFill, NeutralHover, () => { });
        genBtn.OnClick = _ =>
        {
            isFlat = !isFlat;
            genBtn.Value = isFlat ? "Base: Flat" : "Base: Forest";
        };

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Gap = 10,
            Padding = 18,
            BorderRadius = 10,
            Background = new ColoredPlane { Color = CardFill },
            Children =
            [
                new Label(ui, "New Level") { FontSizePx = 18f },
                Row(ui, "Name:", nameInput),
                Row(ui, "Seed:", seedInput),
                new FlexPanel(ui) { Direction = LayoutDirection.Horizontal, Gap = 8, Children = [modeBtn, genBtn] },
                sizeRow,
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    HorizontalAlign = Align.End,
                    Children =
                    [
                        MakeButton(ui, "Cancel", NeutralFill, NeutralHover, Close),
                        MakeButton(ui, "Create", AccentFill, AccentHover, () =>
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
                            var level = new Level
                            {
                                Name = string.IsNullOrWhiteSpace(nameInput.Value) ? "Untitled" : nameInput.Value.Trim(),
                                Generator = gen,
                                Seed = seed,
                                Bounds = bounds,
                                Outside = isVoid ? LevelOutside.Void : LevelOutside.Base,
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

    public static ModalLayer ShowUnsavedConfirm(UIContext ui, Panel root, string actionLabel, Action onDiscard)
    {
        var modal = new ModalLayer(ui);
        void Close() => root.RemoveChild(modal);
        modal.OnDismissRequested = _ => Close();

        var card = new FlexPanel(ui)
        {
            Direction = LayoutDirection.Vertical,
            Gap = 12,
            Padding = 18,
            BorderRadius = 10,
            Background = new ColoredPlane { Color = CardFill },
            Children =
            [
                new Label(ui, "Unsaved changes") { FontSizePx = 18f },
                new Label(ui, $"You have unsaved changes. Discard them and {actionLabel}?") { FontSizePx = 13f, Color = DimText },
                new FlexPanel(ui)
                {
                    Direction = LayoutDirection.Horizontal,
                    Gap = 8,
                    HorizontalAlign = Align.End,
                    Children =
                    [
                        MakeButton(ui, "Cancel", NeutralFill, NeutralHover, Close),
                        MakeButton(ui, "Discard", DangerFill, DangerFill, () => { Close(); onDiscard(); })
                    ]
                }
            ]
        };

        modal.Children = [card];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowFolderOpen(UIContext ui, Panel root, string? startDir, Action<string> onPicked)
    {
        var modal = new ModalLayer(ui);
        var picker = FileSelection.OpenFolder(ui, "Open level", startDir, "Open level folder");
        picker.Width = 620;
        picker.Height = 440;
        picker.CloseWith(modal, onPicked);
        modal.OnDismissRequested = _ => root.RemoveChild(modal);
        modal.Children = [picker];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowFolderSave(UIContext ui, Panel root, string defaultName, string? startDir, Action<string> onPicked)
    {
        var modal = new ModalLayer(ui);
        var picker = FileSelection.SaveFolder(ui, defaultName, "Save", startDir, "Save level folder");
        picker.Width = 620;
        picker.Height = 440;
        picker.CloseWith(modal, onPicked);
        modal.OnDismissRequested = _ => root.RemoveChild(modal);
        modal.Children = [picker];
        root.AddChild(modal);
        return modal;
    }

    public static ModalLayer ShowModelOpen(UIContext ui, Panel root, string? startDir, Action<string> onPicked)
    {
        var modal = new ModalLayer(ui);
        var picker = FileSelection.Open(ui, [".gltf", ".glb"], "Import", startDir, "Import 3D model");
        picker.Width = 620;
        picker.Height = 440;
        picker.CloseWith(modal, onPicked);
        modal.OnDismissRequested = _ => root.RemoveChild(modal);
        modal.Children = [picker];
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
            new Label(ui, label) { Width = 70, FontSizePx = 13f, Color = DimText },
            control
        ]
    };

    private static Button MakeButton(UIContext ui, string text, Vector4 fill, Vector4 hover, Action onClick)
    {
        var plane = new ColoredPlane { Color = fill };
        return new Button(ui, text, plane)
        {
            FontSizePx = 13f,
            Padding = 8,
            BorderRadius = 6,
            OnClick = _ => onClick(),
            OnHoverEnter = _ => plane.Color = hover,
            OnHoverExit = _ => plane.Color = fill
        };
    }
}
