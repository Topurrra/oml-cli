using OutSystems.Model;
using OmlCli.Core.Inspection;
namespace OmlCli.Core.Reviews
{
    static class ReviewModel
    {
        internal static bool Generated(IObjectSignature o) => Kind(o) is "EntityAction" or "Action" or "RoleException"
            || o is OutSystems.Model.Types.ITypeSignature && o is not OutSystems.Model.Data.IEntitySignature
                && o is not OutSystems.Model.Data.IStructureSignature && Kind(o) != "RestStructure";
        internal static string Kind(IObjectSignature o)
        {
            try { return Describe.Kind(o); }
            catch (NullReferenceException) { return ElementPaths.Kind(o); }
        }
    }
}
namespace OmlCli.Core.Checks
{
    static class CheckRules
    {
        internal static string PathOf(IObjectSignature o) => Model.OwnerName(o) ?? ElementPaths.Kind(o);
    }
}
namespace OmlCli.Core.Commands
{
    public static partial class Cli
    {
        internal static int Sites(string[] args) => FindUses([.. args]) ?? 2;
        static Borrowed Open(string file) => Model.Borrow(file);
        static readonly System.Text.Json.JsonSerializerOptions Options = new()
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        internal static int Emit(object value)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(value, Options));
            return 0;
        }
    }
    public static class Reader
    {
        public static int Run(string ss, string[] args)
        {
            Model.ServiceStudioDir = ss;
            if (args is ["map","build", ..]) return MapBuild.Run([.. args]);
            if (args.Length < 2) throw new ArgumentException("Expected a module path.");
            if (args is ["find", _, _, "--uses"]) return Cli.Sites(args);
            if (args is ["find", var name, var file]) return Cli.Emit(Finder.Find(name, file, []));
            using var m = Model.Load(args[1]);
            return Cli.Emit(args switch
            {
                ["inspect", _, .. var options] when options.All(o => o is "--own" or "--history") =>
                    Inspect.Filter(m, options.Contains("--own"), null, options.Contains("--history"), file:args[1]),
                ["describe", _, var path] => Describe.Run(m, path, 2, []),
                ["flow", _, var action] => FlowGraph.Read(m, action, args[1]),
                _ => throw new ArgumentException("Use inspect file [--own], describe file path or flow file action.")
            });
        }
    }
}
