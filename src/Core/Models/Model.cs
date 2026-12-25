using System.Reflection;
using System.Runtime.Loader;
using OmlCli.Core.Authoring;
using OmlCli.Core.Commands;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Applications;
using OutSystems.Model.Data;
using OutSystems.Model.Types;
using ServiceStudio.PluginAPI;

namespace OmlCli.Core.Models;

static class Model
{
    public static string ServiceStudioDir = "";

    public static string InstalledBuild() =>
        Locations.StudioBuild(ServiceStudioDir);

    static IModelServices? services;

    public static IModelServices Services() =>
        services is null ? Timings.Measure("serviceStudioInit", InitServices) : warmPending ? WarmServices() : services;

    // A warm worker started Service Studio before its first command. The first command after WarmBegin that needs the
    // model still gets the lines the start-up wrote on stderr, as in a fresh process (Timings reports the phase as 0).
    static bool warmPending;
    static string initNotes = "";

    public static void WarmUp()
    {
        var previous = Console.Error;
        var notes = new StringWriter();
        Console.SetError(notes);
        try { Services(); }
        finally { Console.SetError(previous); }
        initNotes = notes.ToString();
    }

    public static void WarmBegin() => warmPending = services is not null;

    static IModelServices WarmServices()
    {
        warmPending = false;
        if (initNotes.Length > 0) Console.Error.Write(initNotes);
        return services!;
    }

    static readonly string[] WidgetPlugins = ["Widgets", "NRWidgets", "REST", "RESTService", "SOAP"];
    static readonly string[] NamePropertyNames = ["Name", "Label"];

    static IModelServices InitServices()
    {
        // Load through our own context so each name resolves from the installed Service Studio.
        var context = AssemblyLoadContext.GetLoadContext(typeof(Model).Assembly)!;
        foreach (var name in new[] { "ServiceStudio.BuiltInBehaviors", "ServiceStudio.Presenter",
                     "OutSystems.Model.Implementation.Applications", "OutSystems.Model.Implementation.Keys",
                     "OutSystems.Model.Implementation.Extensions" })
            context.LoadFromAssemblyName(new AssemblyName(name));

        // Init logs before any default logger exists, so register no-op providers under the default id first.
        var providers = OutSystems.Model.DependenciesProviders.Providers.Instance;
        var defaultId =
            typeof(OutSystems.Model.DependenciesProviders.Providers).GetMethod("Get")!.GetParameters()[0]
                .DefaultValue as string;
        providers.Register(
            (OutSystems.Model.DependenciesProviders.ILoggersProvider)NoOp.For(
                typeof(OutSystems.Model.DependenciesProviders.ILoggersProvider)),
            defaultId!);
        providers.Register(
            (OutSystems.Model.DependenciesProviders.ITracerProvider)NoOp.For(
                typeof(OutSystems.Model.DependenciesProviders.ITracerProvider)),
            defaultId!);

        var framework = context.LoadFromAssemblyName(new AssemblyName("ServiceStudio.Framework"));
        framework.GetType("ServiceStudio.Model.API.V1.ModelAPIRuntimeImplementation", throwOnError: true)!
            .GetMethod("Init", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object[] { new Configuration { DeveloperId = "oml-cli" } });

        services = PluginProvider.ModelServices ?? throw new CliError("ModelServices was not initialized.", 2);

        // The headless runtime registers no plugins: load the Reactive widget and integration plugins ourselves.
        var plugins = WidgetPlugins
            .Where(
                p =>
                    File.Exists(
                        Path.Combine(ServiceStudioDir, "Plugins", "ServiceStudio", $"ServiceStudio.Plugin.{p}.dll")))
            .Select(p => context.LoadFromAssemblyName(new AssemblyName($"ServiceStudio.Plugin.{p}"))).ToArray();
        using (context.EnterContextualReflection())
        {
            // Each plugin widget class registers its concrete type through a nested Kind singleton when that
            // class is initialised; Service Studio's start-up does this, headless nothing does.
            foreach (var kind in plugins.SelectMany(LoadableTypes)
                .Where(t => t.Name == "Kind" && t.DeclaringType is not null))
            {
                try
                {
                    _ = kind.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                          ?? kind.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(
                        $"skipped widget kind {kind.DeclaringType!.Name}: {(e.InnerException ?? e).Message}");
                }
            }
            // Service Studio discovers descriptors at start-up; headless nothing does, so register them here.
            foreach (var type in plugins.SelectMany(LoadableTypes)
                         .Where(
                             t =>
                                 !t.IsAbstract
                                 && typeof(ServiceStudio.PluginAPI.Descriptors.CustomObjectDescriptor).IsAssignableFrom(
                                     t)
                                     && t.GetConstructor(Type.EmptyTypes) is not null))
            {
                try
                {
                    // A descriptor's constructor registers it; register explicitly only if it did not.
                    var descriptor =
                        (ServiceStudio.PluginAPI.Descriptors.CustomObjectDescriptor)Activator.CreateInstance(type)!;
                    if (PluginProvider.Implementations.All(d => d.GetType() != type))
                        PluginProvider.RegisterImplementation(descriptor);
                }
                catch (TargetInvocationException e) when (e.InnerException is ArgumentException) { } // same key shipped by two plugins
                catch (Exception e)
                {
                    Console.Error.WriteLine(
                        $"skipped widget descriptor {type.Name}: {(e.InnerException ?? e).Message}");
                }
            }
        }
        return services;
    }

    static IEnumerable<Type> LoadableTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); }
    }

    // phase: the --timings name for this load.
    public static IESpace Load(string path, string phase = "load")
    {
        if (!File.Exists(path)) throw new CliError($"File not found: {path}", 2);
        return Timings.Measure(phase, () => Load(File.ReadAllBytes(path), phase, path));
    }

    // path: the file the bytes came from, for the error when they are not a module.
    // The file each module was loaded from, for a message that names the next call (oml find --in <its folder>).
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IESpace, string> loadedFrom = new();
    internal static string? FileOf(IESpace module) => loadedFrom.TryGetValue(module, out var file) ? file : null;
    // The SHA-256 (hex) of the bytes each module was loaded from: the read store is written for those bytes only
    // (ReadStoreBuild.Refresh).
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IESpace, string> loadedSha = new();
    internal static string? ShaOf(IESpace module) => loadedSha.TryGetValue(module, out var sha) ? sha : null;

    public static IESpace Load(byte[] bytes, string phase = "load", string? path = null)
    {
        try
        {
            RefuseForTest(path);
            var module = Timings.Measure(phase, () => Services().LoadESpace(bytes, null, null, null));
            if (path is not null) loadedFrom.AddOrUpdate(module, Path.GetFullPath(path));
            loadedSha.AddOrUpdate(module, Sha256(bytes));
            return module;
        }
        // A module OutSystems protects (OutSystems Sample Data and other modules of its own): Service Studio's model
        // refuses it outside Service Studio. A known limit, not a bug: a plain error (exit 2), and check, map build and
        // oml watch skip it. The model throws InvalidOperationException (ServiceStudio.Presenter's
        // CheckOpenPermissions, read in Service Studio 11.55's assemblies: a header that does not allow
        // ModuleOperations.Load); one wrapped by reflection is taken too.
        catch (Exception e) when (e is not CliError && RefusalOf(e) is not null)
        { throw new CliError(ProtectedModuleMessage, 2); }
        catch (InvalidDataException e)
        {
            if (IsPackage(path))
                throw new CliError($"{path} is {PackageKind(path!)}, not a module. {PackageNext(path!)}", 2);
            var other =
                Path.GetExtension(path ?? "").ToLowerInvariant() is ".xif"
                ? " It is an extension: read it with oml extension inspect." : "";
            throw new CliError(
                $"Cannot read {path ?? "the module"}: it is not a valid .oml module ({e.Message}).{other}", 2);
        }
    }

    // Service Studio's words when it refuses a protected module, and what oml says instead (it starts with them, so a
    // caller that matches them, such as oml watch or the launcher's guard, still does). --test-refuse-load <text>
    // (tests only): a file whose name contains that text is refused the same way, so the paths that meet such a module
    // can be tested without OutSystems' own files.
    internal const string ProtectedRefusal = "Load is not allowed for this module";
    internal static bool IsProtectedRefusal(string message) =>
        message.Contains(ProtectedRefusal, StringComparison.OrdinalIgnoreCase);
    internal const string ProtectedModuleMessage =
        ProtectedRefusal + ": Service Studio's model does not open this module outside Service Studio "
        + "(OutSystems protects some of its own modules, such as those of OutSystems Sample Data), so oml cannot read it. This is not a bug in oml. "
        + "Open it in Service Studio. To list the referenced elements your own module uses from it, run: oml inspect <your module.oml> --only references.";
    // The model's refusal in the exception or one it wraps (TargetInvocationException, an inner exception), else null.
    static Exception? RefusalOf(Exception? e)
    {
        for (var depth = 0; e is not null && depth < 8; e = e.InnerException, depth++)
            if (e is InvalidOperationException && IsProtectedRefusal(e.Message)) return e;
        return null;
    }
    // A test hook only: set by the hidden option --test-refuse-load <text> (Cli.Run, or the launcher through CoreHost),
    // never by anything else, so nothing refuses a person's real module unless the command line says so.
    internal static string? RefuseLoadsContaining { get; set; }
    static void RefuseForTest(string? path)
    {
        if (path is not null && RefuseLoadsContaining is { Length: > 0 } refused
            && Path.GetFileName(path).Contains(refused, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(ProtectedRefusal + ".");
    }

    // An application (.oap) or solution (.osp) package holds several modules; no module command reads it directly.
    internal static bool IsPackage(string? path) =>
        Path.GetExtension(path ?? "").ToLowerInvariant() is ".oap" or ".osp";
    internal static string PackageKind(string path) =>
        Path.GetExtension(path).Equals(".osp", StringComparison.OrdinalIgnoreCase) ? "a solution package (.osp)"
            : "an application package (.oap)";

    // What to do with a package where a module is expected: the exact commands, with a folder named after the package
    // next to it.
    internal static string PackageNext(string path)
    {
        // The path as it was given (shorter for the agent than the full path), with / so every shell takes it.
        var file = path.Replace('\\', '/');
        var folder =
            (Path.GetDirectoryName(path) is { Length: > 0 } dir ? dir.Replace('\\', '/') + "/" : "")
            + Path.GetFileNameWithoutExtension(path);
        static string Q(string p) => p.Contains(' ') ? "\"" + p + "\"" : p;
        return $"Extract its modules as .oml files: oml app extract {Q(file)} {Q(folder)}, then use them: oml inspect --in {Q(folder)}, oml describe {Q(folder + "/<Module>.oml")} <Element>. oml app list {Q(file)} shows what it holds.";
    }

#if OML_READONLY
    public static IESpace LoadShared(string path) => Load(path);
    public static Borrowed Borrow(string path, string phase = "load") => new(Load(path, phase));
    public static void Release(IESpace module) => module.Dispose();
    static string Sha256(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
#else
    // `oml batch` keeps the modules it only reads, keyed by full path, file write time and length (a hit is then
    // checked by the SHA-256 of the file's bytes), so the next
    // command on the same file skips the load. A file that changed on disk (an `apply` output is a new file) reloads.
    // Code that changes a module must use Load or Take, never Borrow.
    public static bool ShareModules;
    const int SharedKeep = 16;
    public static long SharedCacheHits;
    public static long SharedCacheMisses;
    // sha256: of the bytes the module was loaded from; every hit (LoadShared and Take) checks it via streaming hash
    // so repeated warm reads never allocate a multi-MB byte[] on the LOH.
    static readonly List<(string path, long ticks, long length, string sha256, IESpace module)> shared = new();

    public static Borrowed Borrow(string path, string phase = "load") => new(LoadShared(path, phase));

    public static void ResetSharedCacheStats()
    {
        SharedCacheHits = 0;
        SharedCacheMisses = 0;
    }

    public static IESpace LoadShared(string path, string phase = "load")
    {
        if (!ShareModules) return Load(path, phase);
        var info = new FileInfo(path);
        if (!info.Exists) return Load(path); // throws the usual "File not found"
        var i = shared.FindIndex(s => string.Equals(s.path, info.FullName, StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            var hit = shared[i];
            // Same write time and length is not enough: a file replaced with other bytes of the same length and its old
            // write time put back would read stale. Streaming SHA-256 checks byte-exactness without a full ReadAllBytes.
            if (hit.ticks == info.LastWriteTimeUtc.Ticks && hit.length == info.Length)
            {
                var fileSha = Timings.Measure("cache check", () => Sha256File(info.FullName));
                if (fileSha == hit.sha256)
                {
                    SharedCacheHits++;
                    // LRU promotion: move the hit entry to the back so TrimShared evicts the least-recently-used module.
                    if (i < shared.Count - 1)
                    {
                        shared.RemoveAt(i);
                        shared.Add(hit);
                    }
                    return hit.module;
                }
            }
            hit.module.Dispose();
            shared.RemoveAt(i);
        }
        SharedCacheMisses++;
        var bytes = Timings.Measure(phase, () => File.ReadAllBytes(info.FullName));
        var module = Load(bytes, phase, info.FullName);
        shared.Add((info.FullName, info.LastWriteTimeUtc.Ticks, info.Length, Sha256(bytes), module));
        return module;
    }

    // For a command that changes the module (apply). In an `oml batch`, an open shared copy that still matches the
    // file (write time, length and SHA-256 of its bytes) is handed over and leaves the cache, so no later command
    // sees the changes and a later read loads the file again. The commands that share modules only read them, so
    // the copy is the same as a fresh load.
    public static IESpace Take(string path, string phase = "load")
    {
        if (TakePending(path) is { } held) return held;
        var info = new FileInfo(path);
        var i = ShareModules && info.Exists
            ? shared.FindIndex(s => string.Equals(s.path, info.FullName, StringComparison.OrdinalIgnoreCase)
                                    && s.ticks == info.LastWriteTimeUtc.Ticks && s.length == info.Length)
            : -1;
        if (i < 0) return Load(path, phase);
        if (Sha256File(info.FullName) != shared[i].sha256)
        {
            // Same write time and length, other bytes: the open copy is stale for readers too.
            shared[i].module.Dispose();
            shared.RemoveAt(i);
            return Load(path, phase);
        }
        var module = shared[i].module;
        shared.RemoveAt(i);
        return module;
    }

    static string Sha256(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    // After `apply` in place wrote `bytes` over `path`: the module opened from those bytes becomes the shared copy of
    // the file, so the next command of an `oml batch` (or oml mcp, a warm worker) reads it without loading the file
    // again, as a staged output already is (Borrow). A later reader still checks the file's SHA-256 against these
    // bytes.
    public static void Share(string path, byte[] bytes, IESpace module)
    {
        if (!ShareModules) return;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != bytes.Length) return;
        var i = shared.FindIndex(s => string.Equals(s.path, info.FullName, StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            if (!ReferenceEquals(shared[i].module, module)) shared[i].module.Dispose();
            shared.RemoveAt(i);
        }
        shared.Add((info.FullName, info.LastWriteTimeUtc.Ticks, info.Length, Sha256(bytes), module));
    }

    // A shared module stays open for the next command; any other module is closed now.
    public static void Release(IESpace module)
    {
        if (!shared.Any(s => ReferenceEquals(s.module, module))
            && !pending.Any(p => ReferenceEquals(p.Value.module, module))) Timings.Measure("close", module.Dispose);
    }

    // Chained steps of one `oml batch` (apply A -> B, then apply B -> C): the staged output B that only the next step
    // reads is not written. Its module stays open (a pending output) and the next apply takes it; B is written, with
    // its staged record, only if no step took it (the chain broke), when the run ends. DeferOutputs is set by the run.
    public static readonly HashSet<string> DeferOutputs = new(StringComparer.OrdinalIgnoreCase);
    // Outputs the next step took from memory: these files are never written.
    public static readonly HashSet<string> Held = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (IESpace module, string source)> pending = new(StringComparer.OrdinalIgnoreCase);

    public static bool ShouldDefer(string output) => ShareModules && DeferOutputs.Contains(Path.GetFullPath(output));

    public static void Hold(string output, string source, IESpace module) => pending[Path.GetFullPath(output)] =
        (module, source);

    static IESpace? TakePending(string path)
    {
        if (pending.Count == 0 || !pending.Remove(Path.GetFullPath(path), out var held)) return null;
        Held.Add(Path.GetFullPath(path));
        return held.module;
    }

    // The run ends: an output nobody took is written as an ordinary staged output.
    public static void FlushPending()
    {
        foreach (var (path, held) in pending.ToArray())
        {
            pending.Remove(path);
            try
            {
                if (File.Exists(path)) File.Delete(path);
                Save(held.module, path);
                StagedRecords.Record(path, held.source);
            }
            finally { held.module.Dispose(); }
        }
    }

    // Between commands of one `oml batch`: close the oldest shared modules beyond the keep limit.
    public static void TrimShared()
    {
        while (shared.Count > SharedKeep) { shared[0].module.Dispose(); shared.RemoveAt(0); }
    }

    public static void EndSharing()
    {
        ShareModules = false;
        foreach (var s in shared) s.module.Dispose();
        shared.Clear();
        foreach (var p in pending.Values) p.module.Dispose();
        pending.Clear();
        DeferOutputs.Clear();
        Held.Clear();
    }

#endif
    // A module file: <name>.oml, or a backup that install, apply in place and publish leave (<name>.oml.<time>.bak).
    internal static bool IsModulePath(string path) =>
        Path.GetExtension(path).Equals(".oml", StringComparison.OrdinalIgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(
            path,
            @"\.oml\.\d{8}-\d{6}(-\d+)?\.bak$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

#if !OML_READONLY
    public static void Save(IESpace module, string path, string phase = "save") =>
        Timings.Measure(phase, () => ((IModule)module).Save(path, false));

    // The only overload in OutSystems.Model.V1 is GetValidationMessages(bool includeMessagesFromDescendants):
    // true is the whole module tree, which is what Service Studio's own getValidationMessages tool lists.
    public static IValidationMessage[] All(IESpace module, string phase = "validate") =>
        Timings.Measure(phase, () => ((IObjectSignature)module).GetValidationMessages(true).ToArray());

    public static IValidationMessage[] Errors(IESpace module, string phase = "validate") =>
        All(module, phase).Where(m => m.Type == ValidationMessageType.Error).ToArray();

    public static IValidationMessage[] Warnings(IESpace module, string phase = "validate") =>
        All(module, phase).Where(m => m.Type == ValidationMessageType.Warning).ToArray();

    // inStudio (optional): whether Service Studio shows the same message; null entries are left out of the output.
    public static object[] Grouped(
        IEnumerable<IValidationMessage> errors,
        Func<IValidationMessage, bool?>? inStudio = null,
        string? module = null) =>
        errors.GroupBy(e => e.Id)
            // `hint` (the fix from warnings.md) only when known, so --pretty shows no "hint": null.
            .Select(g => WarningTable.Hint(g.Key) is { } hint
                ? (object)new { id = g.Key, count = g.Count(), hint, samples = Samples(g, inStudio, module) }
                : new { id = g.Key, count = g.Count(), samples = Samples(g, inStudio, module) })
            .ToArray();

    // Read now: apply closes the reopened module before its report is written, and a closed module has no owner names.
    // The same message and detail at several places is one sample: the first owner, then `count` and `alsoAt` (all the
    // other owners), so twenty identical messages cost one entry, not twenty near-copies.
    static object[] Samples(
        IEnumerable<IValidationMessage> group, Func<IValidationMessage, bool?>? inStudio, string? module) =>
        group.GroupBy(e => (e.Message, e.Detail)).Select(same =>
        {
            var e = same.First();
            // module and inStudio are left out when unknown, also with --pretty (an anonymous type would print null).
            var sample = new Dictionary<string, object?>();
            if ((ModuleName(e.Owner) ?? module) is { } name) sample["module"] = name;
            sample["owner"] = OwnerName(e.Owner); sample["message"] = e.Message; sample["detail"] = e.Detail;
            if (ModulePrefixFix(e) is { } fix) sample["fix"] = fix;
            if (inStudio?.Invoke(e) is { } flag) sample["inStudio"] = flag;
            var count = same.Count();
            if (count > 1)
            {
                sample["count"] = count;
                sample["alsoAt"] = same.Skip(1).Select(x => OwnerName(x.Owner)).ToArray();
            }
            return (object)sample;
        }).ToArray();

    // "Can't identify 'JWT' element": an expression that starts with a module name (JWT.Supplier.Name). OutSystems
    // expressions never take the module prefix; the element is written by its own name.
    static string? ModulePrefixFix(IValidationMessage e)
    {
        if (e.Id != "ExpressionUnknownObject" || e.Detail is null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(e.Detail, @"Can't identify '([^']+)'");
        if (!match.Success) return null;
        var word = match.Groups[1].Value;
        var o = e.Owner;
        while (o is not null && o is not IESpace) o = o.Parent;
        if (o is not IESpace space) return null;
        var isModule = ((IModule)space).Name == word || space.References.Any(r => r.Name == word);
        return isModule
            ? $"'{word}' is a module name. An expression names an element without its module: write Entity.Attribute, not {word}.Entity.Attribute." : null;
    }

#endif
    internal static string? ModuleName(IObjectSignature? o)
    {
        for (; o is not null && o is not IESpace; o = o.Parent) { }
        return (o as IModule)?.Name;
    }

    internal static string? OwnerName(IObjectSignature? o)
    {
        var parts = new List<string>();
        for (; o is not null && o is not IESpace; o = o.Parent)
            if (NameOf(o) is { } n) parts.Insert(0, n);
        return parts.Count == 0 ? null : string.Join("/", parts);
    }

    // Many V1 interfaces each declare their own Name; read through whichever one the object implements.
    // Flow nodes such as Assign carry a Label instead. Only string properties count, and a getter that
    // throws (some interfaces on referenced-module proxies) is skipped rather than failing the lookup.
    public static string? NameOf(object o)
    {
        if (FieldMappings.Is(o)) return FieldMappings.Field(o); // the target field names a per-field mapping
        foreach (var p in NameProperties.GetOrAdd(o.GetType(), type =>
                 {
                     var named =
                         NamePropertyNames.SelectMany(
                             property => Reflect.Interfaces(o).Select(i => i.GetProperty(property)))
                         .OfType<PropertyInfo>().Where(p => p.PropertyType == typeof(string)).ToArray();
                     // A Service Studio object without a public model interface (a test case, an assert node): its own
                     // Name or Label.
                     return named.Length > 0
                         || !HiddenKinds.Any(k => type.FullName!.StartsWith(k, StringComparison.Ordinal)) ? named
                         : NamePropertyNames.Select(property => type.GetProperty(property)).OfType<PropertyInfo>()
                             .Where(p => p.PropertyType == typeof(string)).ToArray();
                 }))
        {
            try { if (p.GetValue(o) is string { Length: > 0 } name) return name; }
            catch (TargetInvocationException) { }   // a getter of a proxy may throw: try the next name property
        }
        return o is OutSystems.Model.Logic.Nodes.IStartNode ? "Start" : o is OutSystems.Model.Logic.Nodes.IEndNode
            ? "End" : null;
    }

    // The Name and Label properties NameOf reads, per concrete type, in the order it reads them.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> NameProperties = new();
    // Service Studio classes oml builds that have no public model type: test cases and their nodes, entity diagrams.
    static readonly string[] HiddenKinds =
        [
            "ServiceStudio.Model.TestFlows+",
            "ServiceStudio.Model.TestNodes+",
            "ServiceStudio.Model.Flows+EntityDiagram",
            "ServiceStudio.Model.Nodes+DiagramEntity"];

    static readonly (string name, Func<IESpace, ITypeSignature> get)[] BasicTypes =
    {
        ("Text", m => m.TextType), ("Integer", m => m.IntegerType), ("Long Integer", m => m.LongIntegerType),
        ("Decimal", m => m.DecimalType), ("Boolean", m => m.BooleanType), ("Date Time", m => m.DateTimeType),
        ("Date", m => m.DateType), ("Time", m => m.TimeType), ("Phone Number", m => m.PhoneNumberType),
        ("Email", m => m.EmailType), ("Binary Data", m => m.BinaryDataType), ("Currency", m => m.CurrencyType),
        ("Object", m => m.ObjectType),
        ("Long Integer Identifier", m => m.LongIntegerIdentifierType), (
            "Integer Identifier", m => m.IntegerIdentifierType),
        ("Text Identifier", m => m.TextIdentifierType),
    };

    public static string Describe(IESpace module, ITypeSignature? type) => type switch
    {
        null => "(none)",
        IIdentifierType id => $"{id.Entity?.Name} Identifier",
        IListType list => "List of " + Describe(module, list.ElementType),
        IEntitySignature e => e.Name,
        IStructureSignature s => s.Name,
        _ => BasicTypes.FirstOrDefault(b => ReferenceEquals(b.get(module), type)).name ?? NameOf(type)
            ?? type.GetType().Name,
    };

    // Accepts the names Service Studio shows: "Text", "Long Integer", "Order Identifier", "List of OrderDto", "Order".
    public static ITypeSignature? Resolve(IESpace module, string spec)
    {
        spec = spec.Trim();
        if (spec.StartsWith("List of ", StringComparison.OrdinalIgnoreCase))
            return Resolve(module, spec[8..]) is { } element ? module.GetOrCreateListType(element) : null;
        // Service Studio shows a list type as "Customer List": the same as "List of Customer".
        if (spec.EndsWith(" List", StringComparison.OrdinalIgnoreCase) && spec.Length > 5)
            return Resolve(module, spec[..^5]) is { } item ? module.GetOrCreateListType(item) : null;

        var basic = BasicTypes.FirstOrDefault(b =>
            string.Equals(b.name.Replace(" ", ""), spec.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
        if (basic.name is not null) return basic.get(module);

        var isId = spec.EndsWith(" Identifier", StringComparison.OrdinalIgnoreCase);
        var name = isId ? spec[..^" Identifier".Length] : spec;
        // Same rules as element names: "Module.Entity" qualifies, ambiguity across references is refused.
        var records =
            Refs.All(module).Where(c => c.element is IEntitySignature || (!isId && c.element is IStructureSignature))
            .Select(c => (c.owner, element: (ITypeSignature)c.element))
            // A consumed REST API's structures: "MistralChatRequest", or "Mistral.MistralChatRequest".
            .Concat(
                isId ? []
                    : RestModel.Structures(module).Select(s => (owner: s.client, element: (ITypeSignature)s.structure)))
                        .ToList();
        var record = Refs.Pick(module, name, isId ? "entity" : "entity or structure", records, missingIsNull: true);
        // A freshly created entity has no IdentifierType yet; its Id attribute already carries the type.
        if (isId)
            return record is IEntitySignature entity ? (ITypeSignature?)entity.IdentifierType
                ?? entity.IdentifierAttribute?.DataType : null;
        return record ?? SystemStructure(module, name);
    }

    // A structure the platform puts in every module of the kind (Reactive: Attachment, for email attachments). It is in
    // no list of the public model, only among the module's structure types.
    static ITypeSignature? SystemStructure(IESpace module, string name) =>
        Reflect.Get(module, "StructureTypes") is System.Collections.IEnumerable types
            ? types.Cast<object>()
                .FirstOrDefault(t => t.GetType().Name == "SystemStructure" && NameOf(t) == name) as ITypeSignature
                : null;

    // Resolve for callers that report problems instead of throwing: ambiguity and unknown types become a problem.
    public static ITypeSignature? Resolve(IESpace module, string spec, List<string> problems, string where)
    {
        try { return Resolve(module, spec) ?? Fail(UnknownType(spec)); }
        catch (ModelError e) { return Fail(e.Message); }
        ITypeSignature? Fail(string message) { problems.Add($"{where}: {message}"); return null; }
    }

    // An unknown type gets the same hint as an unknown element.
    public static string UnknownType(string type) => $"unknown type '{type}'. {Refs.ReferenceHint}";
}

class CliError(string message, int exitCode = 1, CliErrorKind kind = CliErrorKind.General) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    // What went wrong, set where the error is raised: recovery and retry branch on it, never on the message text.
    public CliErrorKind Kind { get; } = kind;
}

enum CliErrorKind
{
    General,
    InPlaceRefused,          // oml apply without a staged path in a project that asks first
    StudioStaleToken,        // Service Studio no longer knows the session token
    StudioEditSessionTaken,  // another client already has the module's edit session
    StudioBusy,              // Service Studio is busy with another call
    StudioSnapshotRace,      // a read hit the moment Service Studio swapped its module snapshot
}

// A tool call Service Studio answered with an error: Tool is the MCP tool, Detail the answer without the "<tool>: "
// prefix the message carries.
sealed class StudioToolError(string tool, string detail, CliErrorKind kind)
    : CliError($"{tool}: {detail}", 2, kind)
{
    public string Tool { get; } = tool;
    public string Detail { get; } = detail;
}

// A module that may be shared with the next command of an `oml batch`; disposing it closes it only when it is not
// shared.
readonly struct Borrowed(IESpace module) : IDisposable
{
    public IESpace Module => module;
    public void Dispose() => Model.Release(module);
}
