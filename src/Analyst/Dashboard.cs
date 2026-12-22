using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Specs;

namespace OmlCli;

static class Dashboard
{
    internal static int Run(bool open)
    {
        var root = Workspace.Root;
        if (!ProjectMaintenance.Safe(root, ".oml/oml-config.json")) throw new ArgumentException("Use local project settings.");
        var path = Path.Combine(root, ".oml", "oml-config.json");
        var token = Guid.NewGuid().ToString("N");
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        var url = origin + "/" + token;
        Console.WriteLine(url);
        if (open) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        while (true)
        {
            var request = listener.GetContext();
            using var response = request.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'";
            var r = request.Request;
            if (r.Url?.AbsoluteUri != url) { response.StatusCode = 404; continue; }
            try
            {
                if (r.HttpMethod == "GET")
                {
                    var config = ProjectConfig.Load(root);
                    var state = JsonSerializer.Serialize(new
                    {
                        prefix = config.Get("project.prefix"),
                        schedule = config.Get("library.autoUpdate"),
                        project = Path.GetFileName(root),
                        first = Workspace.FirstPrompt,
                        mode = ProjectMaintenance.Mode(root),
                        maintenance = JsonSerializer.SerializeToNode(ProjectMaintenance.Check(root, true), JsonSerializerOptions.Web),
                        compact = SpecDocs.Resource("OmlCli.compact.md").Replace("\r", "").Split("\n---\n")[1].Trim()
                    });
                    response.ContentType = "text/html; charset=utf-8";
                    response.OutputStream.Write(Encoding.UTF8.GetBytes(Page.Replace("STATE", state)));
                }
                else if (r.HttpMethod == "POST" && r.Headers["Origin"] == origin &&
                    r.ContentType == "application/json" && r.ContentLength64 is > 0 and < 2048)
                {
                    using var reader = new StreamReader(r.InputStream);
                    var body = JsonNode.Parse(reader.ReadToEnd())!.AsObject();
                    if (body["refresh"]?.GetValue<bool>() == true)
                    {
                        var report = ProjectMaintenance.Check(root, false);
                        response.ContentType = "application/json";
                        response.OutputStream.Write(JsonSerializer.SerializeToUtf8Bytes(report, JsonSerializerOptions.Web));
                        continue;
                    }
                    var mode = body["mode"]?.GetValue<string>() ?? ProjectMaintenance.Mode(root);
                    if (mode is not ("off" or "auto" or "notify")) throw new ArgumentException("Invalid refresh mode.");
                    var prefix = body["prefix"]!.GetValue<string>().Trim();
                    var schedule = body["schedule"]!.GetValue<string>();
                    if (prefix.Any(char.IsControl) || schedule is not ("off" or "weekly" or "monthly"))
                        throw new ArgumentException("Invalid project settings.");
                    var json = JsonNode.Parse(File.ReadAllText(path), documentOptions:
                        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
                    void Set(string group, string name, string value)
                    {
                        if (json.ContainsKey(group + "." + name)) json[group + "." + name] = value;
                        else (json[group] ??= new JsonObject())[name] = value;
                    }
                    Set("project", "autoRefresh", mode);
                    Set("project", "prefix", prefix);
                    Set("library", "autoUpdate", schedule);
                    var temp = path + "." + Guid.NewGuid().ToString("N");
                    File.WriteAllText(temp, json.ToJsonString(JsonOutput.EscapedIndented));
                    File.Move(temp, path, true);
                    response.StatusCode = 204;
                }
                else response.StatusCode = 403;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { response.StatusCode = 400; }
        }
    }

    const string Page = """
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
        <title>OML · Analyst</title>
        <style>
        body{max-width:680px;margin:7vh auto;padding:20px;background:#f4f7fa;color:#183143;font:16px/1.6 system-ui}
        section{background:white;padding:24px;margin:18px 0;border:1px solid #d6e1e5;border-radius:14px}
        h1,h2{margin:0 0 12px;line-height:1.2}h2{font-size:20px}small,output{color:#13675f;font-weight:600}
        input,select,button{padding:10px 14px;border-radius:7px;font:inherit;border:1px solid #afc3cb}
        input,select{display:block;width:100%;box-sizing:border-box;margin:6px 0 18px}
        button{background:#165c58;color:white;cursor:pointer;margin:4px 10px 4px 0}button:is(:hover,:focus-visible){background:#0c423d}
        :focus-visible{outline:3px solid #1b55bc;outline-offset:3px}
        details{margin:12px 0}summary{cursor:pointer}h1{overflow-wrap:anywhere}
        </style>
        <small>OML CLI &nbsp; / &nbsp; ANALYST &nbsp; / &nbsp; READ ONLY</small><h1 id="project"></h1>
        <section><h2>Project settings</h2><label>Application prefix<input id="prefix" placeholder="Example, Orders"></label>
        <label>OutSystems library updates<select id="schedule"><option value="off">Off</option><option value="weekly">Weekly</option><option value="monthly">Monthly</option></select></label>
        <label>Project skill and hook updates<select id="mode"><option value="auto">Automatically after updates</option><option value="notify">Notify only</option><option value="off">Off</option></select></label>
        <button id="save">Save settings</button><output id="message" aria-live="polite"></output></section>
        <section><h2>Project files</h2><button id="refresh">Refresh project</button><output id="maintenance" aria-live="polite"></output></section>
        <section><h2>Agent prompts</h2><div id="prompts"></div></section>
        <script>
        const state=STATE, el=id=>document.getElementById(id);
        el('project').textContent=state.project; el('prefix').value=state.prefix; el('schedule').value=state.schedule||'off';
        el('mode').value=state.mode;
        function report(r,applied){
          el('maintenance').textContent=r.skipped||[
            r.updates.length?(applied?'Updated ':'Available updates for ')+r.updates.join(', '):(r.conflicts.length?'No safe updates pending.':'Project files are current.'),
            r.conflicts.length?'Kept local changes in '+r.conflicts.join(', '):''
          ].filter(Boolean).join(' ');
        }
        report(state.maintenance,false);
        el('refresh').onclick=async()=>{
          try{
            const result=await fetch(location.href,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({refresh:true})});
            if(!result.ok)throw Error();
            report(await result.json(),true);
          }catch{el('maintenance').textContent='Could not refresh project files.'}
        };
        el('save').onclick=async()=>{
          el('message').textContent='Saving…';
          try {
            const result=await fetch(location.href,{method:'POST',headers:{'Content-Type':'application/json'},
              body:JSON.stringify({prefix:el('prefix').value,mode:el('mode').value,schedule:el('schedule').value})});
            if(!result.ok)throw Error();
            el('message').textContent='Saved';
          }catch{el('message').textContent='Could not save. Check the project and connection.'}
        };
        for(const [key,label] of [['first','First prompt'],['compact','Compact prompt']]){
          const item=document.createElement('details');
          item.innerHTML='<summary></summary><p></p><button>Copy</button>';
          item.querySelector('summary').textContent=label;
          item.querySelector('p').textContent=state[key];
          const copy=item.querySelector('button');
          copy.onclick=async()=>{try{await navigator.clipboard.writeText(state[key]);copy.textContent='Copied'}catch{copy.textContent='Select the text above'}};
          el('prompts').append(item);
        }
        </script></html>
        """;
}
