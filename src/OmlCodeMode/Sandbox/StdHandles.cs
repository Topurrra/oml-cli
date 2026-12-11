using System.Runtime.InteropServices;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// A detached child must not inherit the caller's stdin/stdout/stderr pipes: whoever reads them (a shell tool, a test
/// harness) would wait for end-of-file until the child ends. Marking this process's own std handles non-inheritable
/// before the start fixes that. </summary>
public static partial class StdHandles
{
    private const int StdInput = -10, StdOutput = -11, StdError = -12;
    private const uint HandleFlagInherit = 1;

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetHandleInformation(nint handle, uint mask, uint flags);

    public static void MakeNonInheritable()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var which in new[] { StdInput, StdOutput, StdError })
        {
            var h = GetStdHandle(which);
            if (h != 0 && h != -1) _ = SetHandleInformation(h, HandleFlagInherit, 0);
        }
    }
}
