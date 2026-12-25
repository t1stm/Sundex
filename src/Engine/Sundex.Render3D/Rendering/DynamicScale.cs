namespace Sundex.Render3D;

/// <summary>Lowers a render scale while frames take longer than they should and raises it again when there's room.</summary>
/// ponytail: goes by the time between frames, so frames that wait for the CPU lower it too, down to Lowest. Use GPU
/// timestamps once that shows.
internal sealed class DynamicScale
{
    private const float Lowest = 0.8f;
    private const int Steps = 4;
    private const float WindowMs = 500f;
    private const int RoomyWindows = 6; // before it goes up a step

    private float _sum;
    private int _frames, _roomy, _step;

    /// <summary>The factor for the render scale, from 0.8 to 1.</summary>
    public float Scale => 1f - (1f - Lowest) * _step / Steps;

    /// <summary>Takes the time since the last frame.</summary>
    public void Add(float frameMs, float targetMs)
    {
        // A pause or a hitch says nothing about the scale.
        if (frameMs > targetMs * 4f) return;
        _sum += frameMs;
        _frames++;
        if (_sum < WindowMs) return;
        var ratio = _sum / _frames / targetMs;
        (_sum, _frames) = (0f, 0);
        _roomy = ratio < 0.85f ? _roomy + 1 : 0;
        if (ratio > 1.02f) _step = Math.Min(_step + (ratio > 1.15f ? 2 : 1), Steps);
        else if (_roomy >= RoomyWindows) (_step, _roomy) = (Math.Max(_step - 1, 0), 0);
    }

    public void Reset() => (_sum, _frames, _roomy, _step) = (0f, 0, 0, 0);
}
