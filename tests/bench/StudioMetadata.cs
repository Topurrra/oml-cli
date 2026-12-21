// dotnet run --file tests/bench/StudioMetadata.cs -- /absolute/path/to/ServiceStudioBridge.dll
// Calls the real bridge cache and server gate with a deterministic stand-in for Service Studio.
#:property PublishAot=false
using System.Reflection;
using System.Diagnostics;
var studio = Assembly.LoadFrom(Path.GetFullPath(args[0])).GetType("ServiceStudioBridge.Studio")!;
var provider = new Provider();
var connection = Activator.CreateInstance(studio.GetNestedType("Connection", BindingFlags.NonPublic)!,
    provider, "test.invalid", "test", "user", null, new object(), true)!;
MethodInfo? Method(string name) => studio.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
object Fetch(bool fresh) => Method("Modules")!.Invoke(null, [connection, fresh])!;
var snapshot = Method("ModuleSnapshot");
var reuse = Method("ModulesForDownload");
ThreadPool.SetMinThreads(16,16);
Fetch(true);
foreach (var scenario in new[]{"pull", "concurrent", "cached"})
{
    for (int round=0;round<5;round++)
    {
        int before=provider.Calls;
        var timer=Stopwatch.StartNew();
        if (scenario=="pull")
        {
            var list=Fetch(true);
            var id=snapshot?.Invoke(null,[connection,list]);
            if (reuse==null) Fetch(true);
            else if (!ReferenceEquals(list,reuse.Invoke(null,[connection,true,id]))) throw new InvalidOperationException("snapshot missed");
        }
        if (scenario=="concurrent")
        {
            using var start=new Barrier(3);
            Task.WaitAll(Enumerable.Range(0,3).Select(_=>Task.Run(()=>{start.SignalAndWait();Fetch(true);})).ToArray());
        }
        if (scenario=="cached") Fetch(false);
        Console.WriteLine($"{scenario} {timer.Elapsed.TotalMilliseconds:F2} ms {provider.Calls-before} server calls");
    }
}
// Reproduce an idle warm-up before the first user-facing versions request.
void Clear() => studio.GetMethod("ServerChanged")!.Invoke(null,null);
var warm = Method("Prefetch");
string[] prefixes = ["Orders"];
for (int i = 0; i < 5; i++)
{
    Clear();
    var start = Stopwatch.StartNew();
    warm?.Invoke(null,[connection,prefixes]);
    var background = start.ElapsedMilliseconds;
    int calls = provider.Calls;
    start.Restart();
    var modules = (List<object>)Fetch(false);
    Method("Versions")!.Invoke(null,[connection, modules[0],false,true]);
    Console.WriteLine($"versions {start.Elapsed.TotalMilliseconds:F2} ms {provider.Calls-calls} server calls ({background} ms prefetch)");
}
if (reuse != null)
{
    var list = Fetch(true);
    var id = snapshot!.Invoke(null,[connection,list]);
    Clear();
    if (ReferenceEquals(list,reuse.Invoke(null,[connection,true,id]))) throw new InvalidOperationException("stale snapshot");
    provider.Fail = true;
    try { Fetch(true); throw new InvalidOperationException("expected failure"); }
    catch (TargetInvocationException) { }
    provider.Fail = false;
    Fetch(true);
    var before = provider.Calls;
    var second = Activator.CreateInstance(connection.GetType(), provider, "test.invalid", "test", "other", null, new object(), true);
    Method("Modules")!.Invoke(null,[second,false]);
    if (provider.Calls != before + 1) throw new InvalidOperationException("account isolation");
    Console.WriteLine("Invalidation, error recovery and account isolation passed.");

    // Exercise the actual dispatch path without needing a live Service Studio process.
    var dispatch = studio.Assembly.GetType("ServiceStudioBridge.Tools")!.GetMethod("Call")!;
    var last = studio.GetField("lastActivity", BindingFlags.NonPublic | BindingFlags.Static)!;
    void InvokeTool(string name) => dispatch.Invoke(null, [new System.Text.Json.Nodes.JsonObject { ["name"] = name }]);
    last.SetValue(null, Environment.TickCount64 - 4000);
    var idleSince = last.GetValue(null);
    for (int i = 0; i < 3; i++) InvokeTool("status");
    if (!Equals(idleSince, last.GetValue(null)) || !(bool)Method("Quiet")!.Invoke(null, null)!)
        throw new InvalidOperationException("diagnostics interrupted idle work");
    InvokeTool("forgetKept");
    if ((bool)Method("Quiet")!.Invoke(null, null)!) throw new InvalidOperationException("missing foreground activity");
    Console.WriteLine("Diagnostic polling preserves idle time and foreground tools interrupt it.");
}
sealed class Provider
{
    public Provider ApplicationManagementService => this;
    public int Calls;
    public bool Fail;
    public object[] ListApplications() => GetModules();
    public object[] GetModuleVersions(string key, DateTime date)
    {
        Interlocked.Increment(ref Calls);
        Thread.Sleep(100);
        return [new { Version=1, VersionId=101 }];
    }
    public object[] GetModules()
    {
        Interlocked.Increment(ref Calls);
        Thread.Sleep(100);
        if (Fail) throw new IOException("test failure");
        return [new { ApplicationName="Orders", Key="one" }, new { ApplicationName="Other", Key="two" }];
    }
}
