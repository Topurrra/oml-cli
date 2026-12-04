namespace OmlDoc;

/// Minimal internal logging facade mirroring the Rust `log` crate. No-op by
/// default; messages are not a stable API and never change conversion behavior.
/// Thread-safe under parallel conversion via Volatile reads + optional per-thread sink.
internal static class Log
{
    private static Action<string>? s_warnSink;
    private static Action<string>? s_debugSink;

    [ThreadStatic]
    internal static Action<string>? ThreadWarnSink;

    [ThreadStatic]
    internal static Action<string>? ThreadDebugSink;

    public static Action<string>? WarnSink
    {
        get => Volatile.Read(ref s_warnSink);
        set => Volatile.Write(ref s_warnSink, value);
    }

    public static Action<string>? DebugSink
    {
        get => Volatile.Read(ref s_debugSink);
        set => Volatile.Write(ref s_debugSink, value);
    }

    public static void Warn(string message) => (ThreadWarnSink ?? Volatile.Read(ref s_warnSink))?.Invoke(message);
    public static void Debug(string message) => (ThreadDebugSink ?? Volatile.Read(ref s_debugSink))?.Invoke(message);
}
