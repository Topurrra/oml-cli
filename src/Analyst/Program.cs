using OmlCli.Docs;
using OmlCli.Map;
using OmlCli.Memory;
using OmlCli.Project;
using OmlCli.Shared.Terminal;
using OmlCli.Studio;

namespace OmlCli;

static class Program
{
    const string Help = """
        OML CLI • Analyst edition (read-only) • Service Studio 11 required
        oml create --ask | dashboard
        oml studio pull --app Name --out modules | studio pull --all --out modules
        oml inspect file.oml [--own] | describe file.oml path | flow file.oml action
        oml find name file.oml [--uses] | code run - | code setup-python (Windows) | code batch (JSON on stdin) | mcp
        oml map build project --in modules | map overview | map impact element
        oml doc read file | doc --search query | doc library status | memory recall query
        """;

    static int Main(string[] args)
    {
        try
        {
            if (args is [] or ["--help" or "-h" or "help"]) { Console.WriteLine(Help); return 0; }
            if (args is ["--version" or "version"])
            {
                Console.WriteLine($"{typeof(Program).Assembly.GetName().Version} analyst (read-only)");
                return 0;
            }
            if (args is ["--library-maintenance"]) return Library.Maintain();
            if (CoreProblem(Locations.ServiceStudio) is { } error) throw new InvalidOperationException(error);
            args = args.Where(a => a is not ("--json" or "--pretty")).ToArray();
            if (args is ["hooks","compact" or "compacted" or "copilot-compact" or "copilot-resume" or "check" or "session"]) return Agent.Hook(args[1]);
            return Dispatch(args);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine(e.GetBaseException().Message);
            return 2;
        }
    }

    internal static int Dispatch(string[] args)
    {
        if (args.Any(a => a is "--force" or "--assets" or "--html" || a.StartsWith("--out", StringComparison.Ordinal))
            && args is not ["studio", "pull", ..]) throw new ArgumentException("Output redirection refused. Generate documents in the workspace.");
        if (args is not (["create" or "dashboard" or "inspect" or "find" or "flow" or "describe" or "doc" or "map" or "memory", ..]
            or ["studio", "pull", ..] or ["code", "run", ..] or ["code", "batch" or "setup-python"] or ["mcp"]))
            throw new ArgumentException("Unavailable in the read-only analyst edition.");
        var config = ProjectConfig.Load(null);
        ProjectSettings.Current = new() { LibraryAutoUpdate = config.Get("library.autoUpdate") };
        if (args is ["doc", "--search", ..] && args.Contains("--library"))
        {
            if (ProjectConfig.Refuse(args) is { } refused) return refused;
            Library.Schedule(args);
        }
        return args switch
        {
            ["dashboard"] or ["dashboard", "--no-open"] => Dashboard.Run(args.Length == 1),
            ["code", "setup-python"] => Python.Setup(),
            ["code", "run", ..] => Python.Run(args[2..]),
            ["code", "batch"] => Agent.Batch(),
            ["mcp"] => Agent.Serve(),
            ["create", ..] => Workspace.Create(args[1..]),
            ["memory", "profile", ..] => Workspace.Profile(args[2..]),
            ["inspect" or "describe" or "flow" or "find", ..] or ["map","build", ..] => RunCore(args),
            ["map", "list" or "overview" or "brief" or "uses" or "data" or "api" or "impact", ..] => MapCommand.Run(args[1..]),
            ["studio","pull", ..] => StudioBridge.Run(args[1..]),
            ["doc","library","status" or "update" or "fetch", ..] => ProjectConfig.Refuse(args) ?? Library.Run(args[2..]),
            ["doc", ..] => DocCommand.Run(args[1..]),
            ["memory","init" or "add" or "list" or "show" or "recall" or "revise" or "retract", ..] => MemoryCommand.Run(args[1..]),
            _ => throw new ArgumentException("Unavailable in the read-only analyst edition. Run oml --help.")
        };
    }

    internal static string? CoreProblem(string ss) => File.Exists(Path.Combine(ss, "OutSystems.Model.V1.dll"))
        ? null : "Install OutSystems Service Studio 11 to use the analyst edition.";

    internal static (int, string) RunCoreCaptured(string[] args)
    {
        var result = ConsoleCapture.Run(() => RunCore(args));
        return (result.Value, result.Stdout);
    }

    static Func<string,string[],int>? reader;
    internal static int RunCore(string[] args)
    {
        var ss = Locations.ServiceStudio;
        var file = Path.Combine(AppContext.BaseDirectory, "OmlCli.Reader.dll");
        if (reader == null)
        {
            using var stream = File.OpenRead(file);
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) != ReaderHash.Value)
                throw new InvalidOperationException("Reader mismatch. Reinstall the analyst edition.");
        }
        reader ??= new ServiceStudioContext(ss, file).LoadFromAssemblyPath(file)
            .GetType("OmlCli.Core.Commands.Reader", true)!.GetMethod("Run")!.CreateDelegate<Func<string,string[],int>>();
        return reader(ss, args);
    }
}
