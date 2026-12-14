using System.Text.Json;

namespace OmlCodeMode.Sandbox;

/// <summary>JSON limits for every frame and value that passes between the host and the guest.</summary>
internal static class GuestJson
{
    /// <summary>The nesting depth of a frame or value, well above the default 64.</summary>
    public const int MaxDepth = 1024;

    public static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = MaxDepth };

    /// <summary>Twice the parse depth, so a value at the limit still fits inside its reply frame.</summary>
    public static readonly JsonWriterOptions WriterOptions = new() { MaxDepth = 2 * MaxDepth };
}
