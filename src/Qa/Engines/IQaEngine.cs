using System.Text.Json;

namespace OmlCli.Qa.Engines;

// What the runner needs from a browser. Two engines:
//   cdp  Chrome DevTools Protocol: reads the DOM, the network (OutSystems calls, rows, server exceptions) and
//        JavaScript errors. Needs remote debugging, which a RemoteDebuggingAllowed=0 policy blocks.
//   uia  Windows UI Automation over a normal browser window: no DevTools, so it works under that policy, but it
//        sees only what the accessibility tree shows (no network, no JavaScript errors, no keyboard).
interface IQaEngine : IDisposable
{
    string Mode { get; }
    // False once the browser exited or the connection to it closed (a session then stops).
    bool Alive { get; }
    // A person can see the window (--headed, or an attached browser that is not headless): a handoff step needs it.
    bool Visible { get; }
    QaNetwork Network { get; }
    Task Navigate(string url);
    Task<long> WaitReady(int timeoutMs);
    // The page helper (see QaScript): locate, focusLast, valueOfLast, selectLast, feedback, invalid, text, table,
    // summary.
    Task<JsonElement> Helper(string method, params object?[] args);
    // Click the element the last locate found (at is that locate's answer).
    Task Activate(JsonElement at);
    // Replace the text of the field the last locate found.
    Task Type(string text);
    Task Press(string key);
    // How long one call to the browser may take, in ms (0: its own limit). The runner sets it to what is left of a
    // step's timeout, so a page that hangs (a script that never ends, an open dialog) fails the step at its own
    // timeout. Also the first call that times out stops all input of that step (BeginStep clears it): nothing is sent
    // after a timeout fired. BeginStep also takes the step's deadline in ms (0: none): its inputs (mouse, keys, text)
    // are timed from the first one, and once the deadline has passed between two inputs nothing more is sent (a drag
    // stops moving, a typed text is not inserted).
    int OperationLimitMs { set; }
    void BeginStep(int deadlineMs = 0);
    // DevTools engine only (UI Automation answers with a usage error): the file input the last locate found takes the
    // files (none clears it); a click at `at` on a control that opens a file chooser, and the chooser takes the files;
    // a drag from `from` that measures its target again after the press.
    Task SetFiles(IReadOnlyList<string> files);
    Task ChooseFiles(JsonElement at, IReadOnlyList<string> files, int waitMs);
    Task Drag(JsonElement from, Func<Task<JsonElement>> target);
    // A PNG of the page, shrunk to fit the limit (QaShot).
    Task<QaShot.Shot> Screenshot(string file, QaShot.Limit limit);
    Task<string> Url();
    Task<QaNetwork.CallResult> ReadCall(QaNetwork.Request request);
    (List<string> Exceptions, List<string> Console) ErrorsSince(int exceptionCount, int consoleCount);
    (int Exceptions, int Console) ErrorCounts();
    // For `browser record`: the next click a person makes in the window, as the page helper's recordAt answers it
    // (target, text, tag, field, and the inputs as they were just before the click). Null when the window was closed.
    Task<JsonElement?> NextClick(CancellationToken cancel);
    // For `browser record`: the fields inside iframes ({ target: "<frame path>|<place>", type, value }), none where the
    // engine does not read them.
    Task<System.Text.Json.Nodes.JsonArray> FrameInputs() => Task.FromResult(new System.Text.Json.Nodes.JsonArray());
}
