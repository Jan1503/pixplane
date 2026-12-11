namespace PixPlane;

/// <summary>The buttons of a game controller at a receiver, as one bit each in its packets.</summary>
[Flags]
public enum PadButtons : ushort
{
    None = 0,
    A = 1 << 0,
    B = 1 << 1,
    X = 1 << 2,
    Y = 1 << 3,
    LB = 1 << 4,
    RB = 1 << 5,
    LT = 1 << 6,
    RT = 1 << 7,
    Back = 1 << 8,
    Start = 1 << 9,
    Up = 1 << 10,
    Down = 1 << 11,
    Left = 1 << 12,
    Right = 1 << 13
}
