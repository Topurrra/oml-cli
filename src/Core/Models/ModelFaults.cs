namespace OmlCli.Core.Models;

// Service Studio's model API refuses some operations with free text only: no error code, and Reflect.Invoke turns the
// original exception into a ModelError with its message. These are the one place that reads those texts; a caller asks
// the question by name.
static class ModelFaults
{
    // The stand-in for a platform extension cannot be made: Service Studio reserves its key.
    public static bool IsReservedKey(Exception e) => Says(e, "reserved");

    // The headless model throws NotImplementedException (or says so) for an operation that needs a Studio dialog.
    public static bool IsNotImplemented(Exception e) => e is NotImplementedException || Says(e, "not implemented");

    // Service Studio's paste checks the activation codes of both modules (IP protection) and answers with one of these.
    public static bool IsPasteRefused(Exception e) => IsNotImplemented(e) || Says(e, "IPP");

    // SaveTextResources fails in this headless build with an abort or a not-implemented.
    public static bool IsTextResourcesRefused(Exception e) => IsNotImplemented(e) || Says(e, "AbortCommandException");

    static bool Says(Exception e, string text) => e.Message.Contains(text, StringComparison.OrdinalIgnoreCase);
}
