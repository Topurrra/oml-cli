using System.Reflection;
using System.Text.Json;

namespace OmlCli;

// oml crash-test [--handlers] (hidden maintainer command, tests/crash-check.ps1). Core side, so Service Studio's assemblies
// are loaded: it makes a small module with `oml new` in a temporary folder, loads it, then throws an unhandled exception on
// a background thread. A good build prints one JSON line on stderr and exits with code 4 (CrashGuard.ExitCode) and never starts
// ServiceStudio.exe. --handlers only lists who subscribed to the process-wide crash events after the module is loaded.
static class CrashTest
{
    internal static int? Run(List<string> args)
    {
        var folder = Path.Combine(Path.GetTempPath(), "oml-crash-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "CrashProbe.oml");
            Cli.New(path, "CrashProbe", null);
            using var module = Model.Load(path);
            if (args.Contains("--handlers"))
            {
                var handlers = Subscribers(typeof(AppContext), null, "UnhandledException")
                    .Concat(Subscribers(typeof(TaskScheduler), null, "UnobservedTaskException")).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new { handlers }));
                return 0;
            }
            var thrower = new Thread(() => throw new InvalidOperationException("oml crash-test: unhandled exception on a background thread")) { IsBackground = true };
            thrower.Start();
            Thread.Sleep(TimeSpan.FromSeconds(30)); // the handler ends the process long before this
            Console.Error.WriteLine("oml crash-test: the unhandled exception did not end the process.");
            return 3;
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch { } }
    }

    static IEnumerable<string> Subscribers(Type owner, object? instance, string eventName)
    {
        var field = owner.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).FirstOrDefault(f => f.Name.Contains(eventName, StringComparison.OrdinalIgnoreCase) && typeof(Delegate).IsAssignableFrom(f.FieldType));
        var value = field?.GetValue(instance) as Delegate;
        return (value?.GetInvocationList() ?? []).Select(d => eventName + ": " + d.Method.DeclaringType?.FullName + "::" + d.Method.Name);
    }
}
