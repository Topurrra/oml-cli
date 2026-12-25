namespace OmlCli.ShellFilter;

internal static class ShellFilterEngine
{
    public sealed record FilterResult(string Output, bool Truncated, bool UsedFallback);

    public static FilterResult Compress(string executable, IReadOnlyList<string> args, string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return new FilterResult("", false, false);

        var cleaned = AnsiAndText.StripAnsiAndProgress(raw);
        var tool = AnsiAndText.BaseToolName(executable);
        try
        {
            var (filtered, truncated) = tool switch
            {
                "git" or "yadm" or "gh" or "glab" => GitFilters.Filter(tool, args, cleaned),
                "dotnet" or "cargo" or "go" or "pytest" or "ruff" or "mypy" or "flake8" or "pylint"
                    or "pip" or "pip3" or "uv" or "poetry" or "make" or "cmake" or "ctest"
                    or "gradle" or "gradlew" or "mvn" or "swift" or "xcodebuild"
                    => BuildFilters.Filter(tool, args, cleaned),
                "npm" or "pnpm" or "yarn" or "bun" or "npx"
                    or "playwright" or "jest" or "vitest" or "mocha"
                    or "tsc" or "eslint" or "biome" or "oxlint" or "prettier"
                    or "next" or "ng" or "prisma"
                    => JsFilters.Filter(tool, args, cleaned),
                "docker" or "podman" or "kubectl" or "oc" or "helm"
                    or "psql" or "sqlcmd" or "terraform" or "tofu" or "aws" or "gcloud" or "az"
                    => CloudFilters.Filter(tool, args, cleaned),
                _ => SystemFilters.Filter(tool, args, cleaned),
            };

            // Never-worse contract: if filtering didn't shrink the ANSI-cleaned text, keep cleaned text.
            if (filtered.Length >= cleaned.Length)
                return new FilterResult(cleaned, false, false);
            return new FilterResult(filtered, truncated, false);
        }
        catch (Exception)
        {
            return new FilterResult(cleaned, false, true);
        }
    }
}
