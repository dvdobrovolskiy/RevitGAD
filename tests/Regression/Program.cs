using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitGAD;

internal class Program
{
    static void Check(bool test, string what)
    {
        if (!test) throw new Exception(what);
        Console.WriteLine("PASS " + what);
    }

    static async Task Main(string[] args)
    {
        string home = Environment.GetEnvironmentVariable("REVITGAD_HOME");
        if (string.IsNullOrEmpty(home) || !Directory.Exists(home) || File.Exists(Config.FilePath)) throw new Exception("Fresh temporary settings required.");
        var cfg = Config.Load();
        Check(cfg.Telemetry && !cfg.AutoApprove && !cfg.Mcp && cfg.InstallId.Length == 32, "fresh defaults and anonymous ID");
        var saved = JsonNode.Parse(File.ReadAllText(Config.FilePath)).AsObject();
        saved["telemetryUrl"] = args[0]+"/api/v1/events/revitgad";
        saved["provider"] = "openai"; saved["openaiModel"] = "gpt-5-mini"; saved["stream"] = false;
        saved["openaiBaseUrl"] = args[0] + "/v1";
        File.WriteAllText(Config.FilePath,saved.ToJsonString());
        Config.SaveApiKey("local-qa-key", Config.ProviderOpenAi);
        cfg = Config.Load();
        Check(cfg.ApiKey=="local-qa-key" && !File.ReadAllText(Config.FilePath).Contains("local-qa-key"),"per-user encrypted provider key");
        Telemetry.StartSession();
        using (var probe = new HttpClient())
        {
            for (int i=0; i<80 && await probe.GetStringAsync(args[0]+"/offline")!="yes"; i++) await Task.Delay(100);
            Check(Directory.GetFiles(Path.Combine(home,"telemetry"),"pending-*.json").Length==1,"failed session upload retained for retry");
        }
        int reads=0;
        var agent = new Agent((name,input,token,turn,stop) => {
            if (name=="get_context") return Task.FromResult("{\"project\":\"live\",\"result\":{\"key\":\"test\",\"title\":\"Synthetic project\"}}");
            if (name!="get_selection" || token!="live") throw new Exception("Unexpected dispatch");
            reads++;
            return Task.FromResult("{\"project\":\"live\",\"result\":[]}");
        });
        var reply = await agent.Ask(cfg,LlmClient.Create(cfg),"test","synthetic prompt",new JsonArray(),_=>{},CancellationToken.None);
        Check(reads==1 && reply.Contains("Selected 0 elements") && reply.Contains("input"),"OpenAI-compatible tool loop, metrics and final answer");
        Check(new History("test","Example").Entries.Count==2,"project history reload");
        try { await agent.Ask(cfg,LlmClient.Create(cfg),"wrong-project","no dispatch",new JsonArray(),_=>{},CancellationToken.None); throw new Exception("Stale project accepted"); }
        catch (InvalidOperationException) { Console.WriteLine("PASS wrong-project request rejected"); }

        var queued = 0;
        var item = new McpDispatch(() => { queued++; return Task.FromResult("ok"); });
        Check(item.CancelBeforeStart("test") && !item.Pending,"queued cancellation");
        item.TryStart();
        Check(queued==0,"cancelled write never executes");
        var live = new McpDispatch(() => { queued++; return Task.FromResult("ok"); });
        live.TryStart(); live.TryStart();
        Check(await live.Completion=="ok" && queued==1 && !live.CancelBeforeStart("late"),"executing callback has one owner");

        var listener = new TcpListener(IPAddress.Loopback,0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        McpServer.Start(port,cfg.McpToken);
        Check(McpServer.Running,"MCP startup");
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:"+port) };
        async Task<HttpResponseMessage> Call(string json) => await http.PostAsync("/mcp",new StringContent(json,Encoding.UTF8,"application/json"));
        var msg = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}";
        Check((await Call(msg)).StatusCode==HttpStatusCode.Unauthorized,"MCP rejects missing token");
        http.DefaultRequestHeaders.Add("Authorization","Bearer "+cfg.McpToken);
        http.DefaultRequestHeaders.Add("Origin","https://example.invalid");
        Check((await Call(msg)).StatusCode==HttpStatusCode.Forbidden,"MCP rejects browser origins");
        http.DefaultRequestHeaders.Remove("Origin");
        using var list = await Call(msg);
        string body = await list.Content.ReadAsStringAsync();
        if (!list.IsSuccessStatusCode) throw new Exception("MCP tools/list failed: " + list.StatusCode + " " + body);
        var tools = JsonNode.Parse(body)["result"]["tools"].AsArray();
        Check(tools.Count==ToolCatalog.Schemas().Count,"authenticated MCP lists the same tools as chat");
        Check(McpServer.TryBeginChat() && !McpServer.TryBeginChat(),"exclusive chat ownership");
        McpServer.EndChat(); McpServer.Stop();

        for (int i=0;i<80;i++)
        {
            using var statusHttp = new HttpClient();
            if ((await statusHttp.GetStringAsync(args[0]+"/ready"))=="ready") break;
            await Task.Delay(100);
        }
        Config.SaveSettings(telemetry:false); Telemetry.Apply(false);
        Telemetry.Send("session",new JsonObject { ["error"]="OptOutFailure" });
        Check(!Config.Load().Telemetry,"opt-out survives reload");
        Telemetry.EndSession();
    }
}
