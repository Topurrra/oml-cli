// A stand-in process named ServiceStudio: stays alive until killed, so a test can talk to the add-on the hook loaded.
// It is a WinExe (no console window when oml studio start runs it); FAKE_HOST_OUT names a file for its one line.
// FAKE_HOST_SELFTEST names a file for the add-on's self-test instead (SelfTest.cs: the add-on's own code on stand-ins
// of Service Studio's types); the process then exits, 0 when every check passed, 1 otherwise.
var bridge = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "ServiceStudioBridge");
var loaded = bridge != null;
if (Environment.GetEnvironmentVariable("FAKE_HOST_SELFTEST") is { Length: > 0 } report)
{
    var results = bridge == null
        ? new List<string>
        {
            "FAIL the add-on is not loaded: start this with DOTNET_STARTUP_HOOKS naming oml studio's hook"
        }
        : SelfTest.Run(bridge);
    File.WriteAllLines(report, results);
    return results.Any(r => r.StartsWith("FAIL", StringComparison.Ordinal)) ? 1 : 0;
}

var line = $"fake host {Environment.ProcessPath} running on .NET {Environment.Version}; add-on loaded: {loaded}";
if (Environment.GetEnvironmentVariable("FAKE_HOST_OUT") is { Length: > 0 } file) File.WriteAllText(file, line);
Console.WriteLine(line);
Thread.Sleep(Timeout.Infinite);
return 0;
