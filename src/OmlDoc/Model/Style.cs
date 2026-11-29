namespace OmlDoc.Model;

/// Fully resolved character style. Tri-state deltas exist only during
/// frontend resolution; by the time content reaches the model every toggle
/// has a definite value.
public readonly record struct Style(bool Bold, bool Italic, bool Strike, bool Code)
{
    public static readonly Style Plain = new(false, false, false, false);
}
