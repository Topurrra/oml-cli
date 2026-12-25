using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli;

// Dashboard handlers for OMLean formal proofs (`oml prove` and `oml prove diff`).
// Read-only with respect to OutSystems modules: builds validated arguments and delegates
// to InProcessCommand / ProveCommand.
static partial class Dashboard
{
    static readonly string[] ProveModes = ["v1", "guard", "math", "nested"];
    static readonly string[] ScaleRoundingPolicies = ["auto", "warn", "fail", "off"];
    static readonly string[] RoundingModes = ["half-away", "floor"];

    static async Task<Reply> ProveAction(JsonObject body)
    {
        var module = ModuleFile(body, "module");
        var action = Words(Str(body, "action"), "the Server Action name");
        var mode = (Str(body, "mode") ?? "v1").ToLowerInvariant();
        if (!ProveModes.Contains(mode, StringComparer.Ordinal))
            throw new BadInput("Profile must be v1, guard, math, or nested.");

        var contract = JsonFile(body, "contract", "The contract file")
            ?? throw new BadInput("Choose a contract .json file.");
        var bindings = JsonFile(body, "bindings", "The bindings file");
        if (mode == "v1" && bindings is null)
            throw new BadInput("Profile 'v1' requires a bindings .json file.");

        var args = new List<string> { "prove", module, action };
        switch (mode)
        {
            case "guard": args.AddRange(["--guard-contract", contract]); break;
            case "math": args.AddRange(["--math-contract", contract]); break;
            case "nested": args.AddRange(["--nested-contract", contract]); break;
            default: args.AddRange(["--contract", contract, "--bindings", bindings!]); break;
        }

        var scaleRounding = Str(body, "scaleRounding")?.ToLowerInvariant();
        if (scaleRounding is not null)
        {
            if (!ScaleRoundingPolicies.Contains(scaleRounding, StringComparer.Ordinal))
                throw new BadInput("Scale-rounding policy must be auto, warn, fail, or off.");
            args.AddRange(["--scale-rounding", scaleRounding]);
        }

        if (body["timeout"] is not null)
            args.AddRange(["--timeout", Number(body, "timeout", 1, 600, 60).ToString(CultureInfo.InvariantCulture)]);

        args.Add("--json");
        var r = await Oml([.. args]);
        return Wrap(r);
    }

    static async Task<Reply> ProveDiff(JsonObject body)
    {
        var before = ModuleFile(body, "before");
        var after = ModuleFile(body, "after");
        var action = Words(Str(body, "action"), "the Server Action name");
        var scale = Number(body, "scale", 0, 12, 2);

        var args = new List<string>
        {
            "prove", "diff", before, after, action,
            "--scale", scale.ToString(CultureInfo.InvariantCulture),
        };

        var rounding = Str(body, "rounding")?.ToLowerInvariant();
        if (rounding is not null)
        {
            if (!RoundingModes.Contains(rounding, StringComparer.Ordinal))
                throw new BadInput("Rounding mode must be half-away or floor.");
            args.AddRange(["--rounding", rounding]);
        }

        if (JsonFile(body, "domains", "The domains file") is { } domains)
            args.AddRange(["--domains", domains]);

        if (body["timeout"] is not null)
            args.AddRange(["--timeout", Number(body, "timeout", 1, 600, 60).ToString(CultureInfo.InvariantCulture)]);

        args.Add("--json");
        var r = await Oml([.. args]);
        return Wrap(r);
    }
}
