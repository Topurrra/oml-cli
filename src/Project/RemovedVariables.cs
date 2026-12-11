namespace OmlCli.Project;

// The environment variables oml used to read for a setting, each with the key of the project configuration that
// replaced it (`oml config set <key> <value>`). oml reads none of them any more: a value in the environment is ignored,
// and `oml config show` and `oml doctor` say so, one line for each variable that is set. This is the one place where
// the old names are spelled.
static class RemovedVariables
{
    static readonly (string Variable, string Replacement)[] Table =
    [
        ("OML_AUTHOR", "use author"),
        ("OML_FLOW_LAYOUT", "use apply.autoLayout"),
        ("OML_STUDIO_URL", "use outsystems.mcpServer"),
        ("OML_STUDIO_PORT", "use outsystems.mcpServer"),
        ("OML_STUDIO_OPEN_WAIT", "use outsystems.openWaitSeconds"),
        ("OML_AUTO_APPROVE_INSTALL", "use autoApprove.install"),
        ("OML_AUTO_APPROVE_PUBLISH", "use autoApprove.publish"),
        ("OML_AUTO_APPROVE_REFERENCES", "use autoApprove.references"),
        ("OML_AUTO_APPROVE_DELETES", "use autoApprove.deletes"),
        ("OML_AUTO_APPROVE_DATA", "use autoApprove.dataDeletion"),
        ("OML_COMMANDS_OFF", "use commands.install, commands.publish, commands.references, commands.studio"),
        ("OML_WARM", "use performance.warm"),
        ("OML_SEARCH_SEMANTIC", "use search.semantic"),
        ("OML_MEMORY_REMINDER", "use memory.reminder"),
        ("OML_LOG", "use usage.log"),
        ("OML_OUTPUT", "use output.format"),
        ("OML_STORE_MAX_KB", "use performance.storeMaxKb"),
        ("OML_EXPR_STRICT", "use apply.strictExpressions"),
        ("OML_NO_CHAIN", "use batch.chainInMemory"),
        ("OML_SCREENSHOT_MAX_WIDTH", "use browser.screenshotMaxWidth"),
        ("OML_SCREENSHOT_MAX_HEIGHT", "use browser.screenshotMaxHeight"),
        ("OML_TESTDATA_URL", "use testing.dataUrl"),
        ("OML_TESTDATA_KEY", "the test-data API takes no key"),
    ];

    // One line for each of these variables that is set in this process's environment.
    internal static List<string> Lines() =>
        Table.Where(t => Environment.GetEnvironmentVariable(t.Variable) is { Length: > 0 })
            .Select(t => $"{t.Variable} is set but ignored: {t.Replacement}").ToList();
}
