using System.Text.Json.Nodes;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

// `oml studio permit`: the person's permit for their own agent (StudioPermit.cs has the rules and the file).
//   oml studio permit the permit now in force, or that there is none (anyone may read it)
//   oml studio permit --until <time> --environment <host>   make or replace it (a person only; at most 24 hours ahead)
//   oml studio permit --revoke                              remove it (a person only)
static partial class StudioBridge
{
    // The permit as a reader sees it (oml studio permit, the dashboard): nothing here changes it.
    internal static JsonObject PermitRecord()
    {
        var permit = StudioLaunch.ReadPermit(out var problem);
        if (permit is not null)
        {
            var o = StudioLaunch.DescribePermit(permit);
            o["next"] = "oml studio permit --revoke (in your own terminal) ends it now.";
            return o;
        }
        var none = new JsonObject
        {
            ["permit"] = false,
            ["note"] = problem ?? "There is no permit: an agent cannot start Service Studio or open a file in it."
        };
        none["next"] =
            $"The person allows their agent with `{StudioLaunch.PermitUsage}` in their own terminal (at most 24 hours).";
        return none;
    }

    static int Permit(string[] args)
    {
        if (args.Length == 0)
        {
            TerminalOutput.PrintNode(PermitRecord());
            return 0;
        }
        const string Forms = "oml studio permit | --revoke | --until <HH:mm | date-time> --environment <host>";
        if (args is ["--revoke"])
        {
            if (StudioLaunch.PermitCreationRefusal("Revoking a permit", "oml studio permit --revoke") is { } refusal)
                return Problem(refusal);
            var existed = File.Exists(StudioLaunch.PermitFile);
            try { if (existed) File.Delete(StudioLaunch.PermitFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Problem($"Could not remove the permit {StudioLaunch.PermitFile}: {e.Message}");
            }
            var o = new JsonObject { ["permit"] = false, ["revoked"] = existed };
            if (!existed) o["note"] = "There was no permit.";
            TerminalOutput.PrintNode(o);
            return 0;
        }
        string? until = null, environment = null;
        for (var i = 0; i < args.Length; i += 2)
        {
            if (args[i] is not ("--until" or "--environment"))
                return Problem($"Unknown option {args[i]}. oml studio permit takes {Forms}.");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(args[i + 1]))
                return Problem($"{args[i]} needs a value. oml studio permit takes {Forms}.");
            ref var slot = ref (args[i] == "--until" ? ref until : ref environment);
            if (slot is not null) return Problem($"Repeated option {args[i]}: give it once.");
            slot = args[i + 1];
        }
        if (until is null || environment is null)
            return Problem($"A permit needs both --until and --environment: {StudioLaunch.PermitUsage}.");
        if (StudioLaunch.PermitCreationRefusal("A permit") is { } notPerson) return Problem(notPerson);
        var host = StudioLaunch.NormalizeHost(environment);
        if (host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return Problem(
                $"--environment takes the host Service Studio is signed in to, such as myenv.outsystemscloud.com, not '{environment}'.");
        if (!StudioLaunch.TryParseUntil(until, DateTime.UtcNow, out var untilUtc, out var error)) return Problem(error);
        if (StudioLaunch.WritePermit(host, untilUtc) is { } failed) return Problem(failed);
        TerminalOutput.PrintNode(StudioLaunch.Created(PermitRecord()));
        return 0;
    }
}
