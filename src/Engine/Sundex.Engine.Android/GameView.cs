using Android.Content;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Java.Lang;

namespace Sundex.Engine.Android;

/// <summary>The surface that the game draws to, which also takes touches and typed text.</summary>
internal sealed class GameView : SurfaceView, ISurfaceHolderCallback2
{
    private readonly AndroidGame _game;

    public GameView(Context context, AndroidGame game) : base(context)
    {
        _game = game;
        Focusable = true;
        FocusableInTouchMode = true;
        // Android lays a pale highlight over a focused view after a key press, and here that is the whole game.
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) DefaultFocusHighlightEnabled = false;
        Holder!.AddCallback(this);
    }

    public void SurfaceCreated(ISurfaceHolder holder) { }
    public void SurfaceChanged(ISurfaceHolder holder, [GeneratedEnum] global::Android.Graphics.Format format, int width, int height)
    {
        HoldFrameRate(_game.FrameRateLimit);
        _game.SetSurface(holder.Surface, width, height);
    }

    /// <summary>A display with a variable refresh rate goes down to the game's limit, even where it has no mode for that.</summary>
    public void HoldFrameRate(int limit)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(36) && Display is { HasArrSupport: true } && Holder?.Surface is { IsValid: true } surface)
            surface.SetFrameRate(limit, (int)SurfaceFrameRateCompatibility.FixedSource);
    }

    // The surface is gone once this returns, so it waits until the game has let go of it.
    public void SurfaceDestroyed(ISurfaceHolder holder) => _game.SetSurface(null, 0, 0);
    public void SurfaceRedrawNeeded(ISurfaceHolder holder) { }

    public override bool OnTouchEvent(MotionEvent? e) => e is not null && _game.OnTouch(e);

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && insets is not null)
        {
            // Bars that are hidden take no room.
            var area = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            _game.SetSafeArea(area.Left, area.Top, area.Right, area.Bottom, insets.GetInsets(WindowInsets.Type.Ime()).Bottom);
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(28) && insets?.DisplayCutout is { } cutout)
            _game.SetSafeArea(cutout.SafeInsetLeft, cutout.SafeInsetTop, cutout.SafeInsetRight, cutout.SafeInsetBottom, 0);
        else _game.SetSafeArea(0, 0, 0, 0, 0);
        return base.OnApplyWindowInsets(insets);
    }

    /// <summary>Whether something in the game has the text cursor. The on-screen keyboard only gets keys to look at then.</summary>
    public bool TakesText { get; set; }

    public override bool OnCheckIsTextEditor() => TakesText;

    public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs)
    {
        if (!TakesText) return null;
        if (outAttrs is not null)
        {
            outAttrs.InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions;
            outAttrs.ImeOptions = ImeFlags.NoFullscreen | ImeFlags.NoExtractUi;
        }
        return new Connection(this, _game);
    }

    private sealed class Connection(GameView view, AndroidGame game) : BaseInputConnection(view, false)
    {
        public override bool CommitText(ICharSequence? text, int newCursorPosition)
        {
            if (text?.ToString() is { } typed) game.OnText(typed);
            return true;
        }

        public override bool DeleteSurroundingText(int beforeLength, int afterLength)
        {
            for (var i = 0; i < beforeLength; i++) game.OnBackspace();
            return true;
        }
    }
}
