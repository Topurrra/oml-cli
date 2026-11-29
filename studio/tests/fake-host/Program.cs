// A stand-in process named ServiceStudio: stays alive until killed, so a test can talk to the add-on the hook loaded.
// It is a WinExe (no console window when oml studio start runs it); FAKE_HOST_OUT names a file for its one line.
var loaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "ServiceStudioBridge");
var line = $"fake host {Environment.ProcessPath} running on .NET {Environment.Version}; add-on loaded: {loaded}";
if (Environment.GetEnvironmentVariable("FAKE_HOST_OUT") is { Length: > 0 } file) File.WriteAllText(file, line);
Console.WriteLine(line);
Thread.Sleep(Timeout.Infinite);
