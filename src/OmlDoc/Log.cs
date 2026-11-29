namespace OmlDoc;

/// Minimal internal logging facade mirroring the Rust `log` crate. No-op by
/// default; messages are not a stable API and never change conversion behavior.
internal static class Log
{
    public static Action<string>? WarnSink { get; set; }
    public static Action<string>? DebugSink { get; set; }

    public static void Warn(string message) => WarnSink?.Invoke(message);
    public static void Debug(string message) => DebugSink?.Invoke(message);
}
