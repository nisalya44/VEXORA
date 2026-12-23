namespace Vexora.Core;

/// <summary>Order matches the Preferences drop-down and the saved number.</summary>
public enum WheelAction { Ignore, Volume, Position, PositionReversed }

/// <summary>Turns raw wheel deltas into whole notches. Touchpads send many small deltas, so the remainder is kept.</summary>
public sealed class WheelNotches
{
    public const int Notch = 120;
    private int _rest;

    public int Add(int delta)
    {
        if (Math.Sign(delta) != Math.Sign(_rest)) _rest = 0;   // a change of direction starts again
        _rest += delta;
        int steps = _rest / Notch;
        _rest -= steps * Notch;
        return steps;
    }
}
