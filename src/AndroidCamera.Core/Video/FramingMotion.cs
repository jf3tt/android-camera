namespace AndroidCamera.Core.Video;

/// <summary>
/// Moves the crop towards where the faces are, smoothly: each of the crop's centre and height follows its target with a
/// critically damped spring (no overshoot, no bounce); a dead zone keeps small movements of the head from moving the crop;
/// after nobody has been seen for <see cref="HoldSeconds"/> it eases back to the whole frame. Time is passed in, so this
/// is deterministic and unit tested. Not thread-safe: the frame thread owns it.
/// </summary>
public sealed class FramingMotion(FrameSize frame)
{
    /// <summary>How long the crop stays where it is after the last face was seen.</summary>
    public const double HoldSeconds = 3.0;

    /// <summary>A new target closer than this (a fraction of the crop's width or height) does not move the crop.</summary>
    public const double PositionDeadZone = 0.08;

    /// <summary>A new target whose size differs by less than this fraction does not resize the crop.</summary>
    public const double SizeDeadZone = 0.12;

    /// <summary>The time the crop takes to (nearly) reach its target: at speed 0 (smoothest) and 1 (fastest).</summary>
    public const double SlowSmoothTime = 1.6, FastSmoothTime = 0.3;

    /// <summary>Returning to the whole frame is calmer than following.</summary>
    public const double ReturnSlowdown = 1.5;

    private readonly CropRect _full = CropRect.Full(frame);
    private Axis _x = new(frame.Width / 2.0), _y = new(frame.Height / 2.0), _h = new(frame.Height);
    private CropRect _target = CropRect.Full(frame);
    private CropRect _content = CropRect.Full(frame);
    private double _lastSeen = double.NegativeInfinity;

    /// <summary>Where the crop is heading.</summary>
    public CropRect Target => _target;

    /// <summary>Where the crop is now (always inside the frame, with the frame's aspect ratio).</summary>
    public CropRect Current => GeometryOf(_x.Value, _y.Value, _h.Value);

    /// <summary>Whether the crop is (back) at the whole frame and not moving.</summary>
    public bool AtRest => _target == _full && _x.Settled && _y.Settled && _h.Settled && Current.IsFull(frame);

    /// <summary>
    /// Takes the outcome of one detection: the crop that frames the faces, or null when nobody was found.
    /// <paramref name="content"/> is the picture without letterbox bars.
    /// </summary>
    public void Observe(CropRect? framing, CropRect content, double now)
    {
        _content = content;
        if (framing is { } f)
        {
            _lastSeen = now;
            if (_target == _full || Moved(_target, f)) _target = f;
        }
        else if (now - _lastSeen >= HoldSeconds)
        {
            _target = _full;
        }
    }

    /// <summary>Starts easing back to the whole frame now (auto framing was turned off).</summary>
    public void Release()
    {
        _target = _full;
        _lastSeen = double.NegativeInfinity;
    }

    /// <summary>Jumps to the whole frame with no motion (after an error).</summary>
    public void Reset()
    {
        Release();
        _x = new(_full.CenterX);
        _y = new(_full.CenterY);
        _h = new(_full.Height);
    }

    /// <summary>Advances the crop by <paramref name="dt"/> seconds at the given speed (0 smoothest, 1 fastest) and returns it.</summary>
    public CropRect Step(double dt, double speed)
    {
        dt = Math.Clamp(dt, 0, 0.25); // a stall must not fling the crop
        double smooth = SlowSmoothTime + (FastSmoothTime - SlowSmoothTime) * Math.Clamp(speed, 0, 1);
        if (_target == _full) smooth *= ReturnSlowdown;
        _h.Step(_target.Height, smooth, dt);
        _x.Step(_target.CenterX, smooth, dt);
        _y.Step(_target.CenterY, smooth, dt);
        return Current;
    }

    private static bool Moved(CropRect from, CropRect to) =>
        Math.Abs(to.CenterX - from.CenterX) > PositionDeadZone * from.Width ||
        Math.Abs(to.CenterY - from.CenterY) > PositionDeadZone * from.Height ||
        Math.Abs(to.Height - from.Height) > SizeDeadZone * from.Height;

    private CropRect GeometryOf(double cx, double cy, double h)
    {
        double aspect = (double)frame.Width / frame.Height;
        var raw = CropRect.FromCenter(cx, cy, h * aspect, h);
        // Easing back to the whole frame is the original picture, bars included; otherwise stay off the bars.
        var bounds = _target == _full ? _full : _content;
        return FramingGeometry.Constrain(raw, frame, bounds);
    }

    /// <summary>One coordinate on a critically damped spring (the closed-form step used by game cameras' SmoothDamp).</summary>
    private struct Axis(double value)
    {
        private const double SettleDistance = 0.25, SettleSpeed = 0.5;

        public double Value = value;
        private double _velocity;

        public readonly bool Settled => _velocity == 0;

        public void Step(double target, double smoothTime, double dt)
        {
            if (dt <= 0) return;
            double omega = 2 / Math.Max(1e-3, smoothTime);
            double x = omega * dt;
            double decay = 1 / (1 + x + 0.48 * x * x + 0.235 * x * x * x);
            double change = Value - target;
            double temp = (_velocity + omega * change) * dt;
            _velocity = (_velocity - omega * temp) * decay;
            double next = target + (change + temp) * decay;
            // No overshoot, and stop exactly on the target once close and slow (so a still crop costs nothing).
            if ((target - Value > 0) == (next > target) || (Math.Abs(next - target) < SettleDistance && Math.Abs(_velocity) < SettleSpeed))
            {
                next = target;
                _velocity = 0;
            }
            Value = next;
        }
    }
}
