using System.Reflection;
using System.Text.Json;
using OmlCli.Core.Packaging;
using OmlCli.Shared;

namespace OmlCli.Core.Commands;

// oml crash-test [--handlers] (hidden maintainer command, tests/crash-check.ps1). Core side, so Service Studio's
// assemblies are loaded: it makes a small module with `oml new` in a temporary folder, loads it, then throws an
// unhandled exception on a background thread. A good build prints one JSON line on stderr and exits with code 4
// (CrashGuard.ExitCode) and never starts ServiceStudio.exe. --handlers only lists who subscribed to the process-wide
// crash events after the module is loaded. The other paths a crash takes, each after the module is loaded:
//   --main           throws on the command's own thread: the launcher's guard (Program.Guard) reports it, exit code 4.
//   --main-system    throws Service Studio's refusal of a system module there: its own message and hint, exit code 2.
//   --step           an `oml batch` step whose command throws: prints {"exitCode", "output"} of that step (4).
//   --step-system    the same with the system-module refusal (2).
//   --main-range     an ArgumentOutOfRangeException on the command's thread (an index bug in oml): exit code 4, not 2.
//   --main-path      an ArgumentException of exactly that type (what Path and File throw for a bad path): exit code 2.
//   --step-range     an oml batch step that throws ArgumentOutOfRangeException: that step's exit code 4.
//   --app            a NullReferenceException inside the guard of oml app, oml extension and template creation
//                    (Packages.Guard): exit code 4 through Program.Guard, never a failed item (1).
//   --app-item oml's own refusal (ModelError) inside that guard: still a failed item, {saved: false, problems}, 1.
//   --hang-exit      the background-thread crash with a ProcessExit handler that never returns, so Environment.Exit
//                    hangs: CrashGuard's watchdog ends the process after 5 s, still with exit code 4.
static class CrashTest
{
    internal const string SystemModuleMessage = "System modules cannot be loaded (oml crash-test).";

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
            if (args.Contains("--main"))
                throw new InvalidOperationException("oml crash-test: unhandled exception on the command thread");
            if (args.Contains("--main-system")) throw new InvalidOperationException(SystemModuleMessage);
            if (args.Contains("--main-range"))
                throw new ArgumentOutOfRangeException("index", "oml crash-test: an index bug on the command thread");
            if (args.Contains("--main-path")) throw new ArgumentException("oml crash-test: the path is not valid");
            if (args.Contains("--app"))
                return Packages.Guard(() => throw new NullReferenceException("oml crash-test: a crash inside oml app"));
            if (args.Contains("--app-item"))
                return Packages.Guard(() => throw new ModelError("oml crash-test: the package refused"));
            if (args.Contains("--step") || args.Contains("--step-system") || args.Contains("--step-range"))
            {
                Exception thrown =
                    args.Contains("--step") ? new InvalidOperationException("oml crash-test: a batch step that throws")
                    : args.Contains("--step-range")
                        ? new ArgumentOutOfRangeException("index", "oml crash-test: a batch step with an index bug")
                    : new InvalidOperationException(SystemModuleMessage);
                var (code, output) = Cli.CrashedStep(thrown);
                Console.WriteLine(JsonSerializer.Serialize(new { exitCode = code, output }));
                return 0;
            }
            if (args.Contains("--hang-exit"))
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Thread.Sleep(Timeout.Infinite);
            var thrower =
                new Thread(
                    () =>
                        throw new InvalidOperationException(
                            "oml crash-test: unhandled exception on a background thread"))
                { IsBackground = true };
            thrower.Start();
            Thread.Sleep(TimeSpan.FromSeconds(30)); // the handler ends the process long before this
            Console.Error.WriteLine("oml crash-test: the unhandled exception did not end the process.");
            return 3;
        }
        finally { BestEffort.DeleteFolder(folder); }
    }

    static IEnumerable<string> Subscribers(Type owner, object? instance, string eventName)
    {
        var field =
            owner.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .FirstOrDefault(
                    f =>
                        f.Name.Contains(eventName, StringComparison.OrdinalIgnoreCase)
                        && typeof(Delegate).IsAssignableFrom(f.FieldType));
        var value = field?.GetValue(instance) as Delegate;
        return (value?.GetInvocationList() ?? [])
            .Select(d => eventName + ": " + d.Method.DeclaringType?.FullName + "::" + d.Method.Name);
    }
}
