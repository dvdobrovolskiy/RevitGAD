// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGAD
{
    /// <summary>Authenticated loopback MCP transport. The host supplies the same Revit dispatcher and tools used by the chat pane.</summary>
    public static class McpServer
    {
        public const string ProtocolVersion = "2025-06-18";
        public const string Endpoint = "/mcp";
        public const int DefaultPort = 7716;
        private const int MaxBody = 16 * 1024 * 1024;
        private const int MaxResultChars = 60000;     // one tool result handed to the client
        private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(30);

        private static TcpListener _listener;
        private static CancellationTokenSource _cts;
        private static JsonArray _tools;
        private static readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private static int _inFlight;
        private static string _token;
        private static string _activeTool;
        private static long _activeSince;


        /// <summary>Port the server listens on, or 0 when stopped.</summary>
        public static int Port { get; private set; }
        public static bool Running => _listener != null;
        /// <summary>Why the last Start failed (port busy, ...), or null.</summary>
        public static string LastError { get; private set; }

        /// <summary>Set by the chat while a turn runs: tool calls from outside are refused meanwhile.</summary>
        public static volatile bool ChatBusy;
        internal static Func<string, JsonObject, CancellationToken, Task<string>> ExecuteTool;
        internal static Func<bool> WaitingForHost;
        internal static bool TryBeginChat()
        {
            if (!_gate.Wait(0)) return false;
            ChatBusy = true;
            return true;
        }
        internal static void EndChat() { ChatBusy = false; _gate.Release(); }
        /// <summary>True while a tool call from a client is executing (the chat waits for it).</summary>
        public static bool CallInFlight => Volatile.Read(ref _inFlight) > 0;

        /// <summary>Start, stop or restart to match the saved settings.</summary>
        public static void Apply(Config cfg)
        {
            if (cfg == null) return;
            if (!cfg.Mcp) { Stop(); return; }
            if (Running && Port == cfg.McpPort && _token == cfg.McpToken) return;
            Stop();
            Start(cfg.McpPort, cfg.McpToken);
        }

        public static void Start(int port, string token)
        {
            if (Running) return;
            LastError = null;
            if (string.IsNullOrEmpty(token)) { LastError = "no token in config.json"; return; }
            try
            {
                _tools = BuildTools();
                _token = token;
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                _listener = l;
                Port = port;
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                Task.Run(() => AcceptLoop(l, ct));
                Log("MCP server listening on http://127.0.0.1:" + port + Endpoint + " (the MCP button for the Claude Code command).");
            }
            catch (Exception ex)
            {
                LastError = ex is SocketException ? "port " + port + " is busy (" + ex.Message + ")" : ex.Message;
                _listener = null; Port = 0;
                Log("MCP server could not start: " + LastError);
            }
        }

        public static void Stop()
        {
            var l = _listener;
            if (l == null) return;
            _listener = null; Port = 0;
            try { _cts?.Cancel(); } catch { }
            try { l.Stop(); } catch { }
            _cts = null;
        }

        /// <summary>The line to paste into a terminal once; the token is the only secret.</summary>
        public static string RegisterCommand(Config cfg) =>
            "claude mcp add --transport http revitgad http://127.0.0.1:" + cfg.McpPort + Endpoint +
            " --header \"Authorization: Bearer " + cfg.McpToken + "\"";

        public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        // ---------------------------------------------------------------- HTTP

        private static async Task AcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
                _ = Task.Run(() => Handle(c));
            }
        }

        private class Request
        {
            public string Method, Path;
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public string Header(string n) => Headers.TryGetValue(n, out var v) ? v : null;
        }

        private static async Task Handle(TcpClient client)
        {
            using (client)
            using (var cts = new CancellationTokenSource(IoTimeout))
            {
                NetworkStream s;
                try { client.NoDelay = true; s = client.GetStream(); } catch { return; }
                try
                {
                    var req = await ReadRequest(s, cts.Token);
                    if (req == null) { await Write(s, 400, "text/plain", "bad request", null, cts.Token); return; }

                    // The tool call itself may wait for the user (confirmation dialog), so no I/O timeout applies to it.
                    var (code, type, body, extra) = await Route(req);
                    using (var wcts = new CancellationTokenSource(IoTimeout))
                        await Write(s, code, type, body, extra, wcts.Token);
                }
                catch (Exception ex)
                {
                    try
                    {
                        using (var wcts = new CancellationTokenSource(IoTimeout))
                            await Write(s, 500, "text/plain", ex.Message, null, wcts.Token);
                    }
                    catch { }
                }
            }
        }

        private static async Task<Request> ReadRequest(NetworkStream s, CancellationToken ct)
        {
            var buf = new byte[8192];
            var head = new MemoryStream();
            int headEnd = -1;
            while (headEnd < 0)
            {
                int n = await s.ReadAsync(buf, 0, buf.Length, ct);
                if (n == 0) return null;
                head.Write(buf, 0, n);
                if (head.Length > 64 * 1024) return null;
                headEnd = IndexOf(head.GetBuffer(), (int)head.Length, "\r\n\r\n");
            }

            var text = Encoding.ASCII.GetString(head.GetBuffer(), 0, headEnd);
            var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new Request { Method = first[0].ToUpperInvariant(), Path = first[1] };
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            // body: whatever came with the headers, then the rest by Content-Length or chunked
            int already = (int)head.Length - (headEnd + 4);
            var body = new MemoryStream();
            body.Write(head.GetBuffer(), headEnd + 4, already);

            bool chunked = (req.Header("Transfer-Encoding") ?? "").IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
            if (chunked)
            {
                req.Body = await ReadChunked(s, body, buf, ct);
                return req.Body == null ? null : req;
            }

            int len = 0;
            int.TryParse(req.Header("Content-Length") ?? "0", out len);
            if (len < 0 || len > MaxBody) return null;
            while (body.Length < len)
            {
                int n = await s.ReadAsync(buf, 0, (int)Math.Min(buf.Length, len - body.Length), ct);
                if (n == 0) return null;
                body.Write(buf, 0, n);
            }
            req.Body = body.ToArray();
            if (req.Body.Length > len) Array.Resize(ref req.Body, len);
            return req;
        }

        /// <summary>Minimal chunked decoder (Node's fetch sends Content-Length, but a proxy might not).</summary>
        private static async Task<byte[]> ReadChunked(NetworkStream s, MemoryStream pending, byte[] buf, CancellationToken ct)
        {
            var raw = pending;   // everything received so far, not yet decoded
            int pos = 0;
            var outp = new MemoryStream();
            while (true)
            {
                int lineEnd;
                while ((lineEnd = IndexOf(raw.GetBuffer(), (int)raw.Length, "\r\n", pos)) < 0)
                    if (!await More(s, raw, buf, ct)) return null;
                string sizeLine = Encoding.ASCII.GetString(raw.GetBuffer(), pos, lineEnd - pos);
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int size) || size < 0) return null;
                pos = lineEnd + 2;
                if (size == 0) return outp.ToArray();   // trailers ignored
                while (raw.Length < pos + size + 2)
                    if (!await More(s, raw, buf, ct)) return null;
                outp.Write(raw.GetBuffer(), pos, size);
                if (outp.Length > MaxBody) return null;
                pos += size + 2;
            }
        }

        private static async Task<bool> More(NetworkStream s, MemoryStream into, byte[] buf, CancellationToken ct)
        {
            int n = await s.ReadAsync(buf, 0, buf.Length, ct);
            if (n == 0) return false;
            into.Write(buf, 0, n);
            return true;
        }

        private static int IndexOf(byte[] hay, int len, string needle, int from = 0)
        {
            for (int i = from; i <= len - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        private static async Task Write(NetworkStream s, int code, string type, string body, string extraHeaders, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(body ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(Reason(code)).Append("\r\n");
            if (bytes.Length > 0) sb.Append("Content-Type: ").Append(type).Append("; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
            sb.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
            sb.Append("\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            await s.WriteAsync(head, 0, head.Length, ct);
            if (bytes.Length > 0) await s.WriteAsync(bytes, 0, bytes.Length, ct);
            await s.FlushAsync(ct);
        }

        private static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                default: return "Internal Server Error";
            }
        }

        // ---------------------------------------------------------------- routing + JSON-RPC

        private static async Task<(int code, string type, string body, string extra)> Route(Request req)
        {
            string path = req.Path.Split('?')[0].TrimEnd('/');
            if (!string.Equals(path, Endpoint, StringComparison.Ordinal))
                return (404, "text/plain", "RevitGAD MCP server: the endpoint is " + Endpoint, null);

            // A browser page cannot reach this server: loopback plus a token, and no cross-origin requests at all.
            if (req.Header("Origin") != null)
                return (403, "text/plain", "cross-origin requests are not accepted", null);
            if (!Authorized(req.Header("Authorization")))
                return (401, "text/plain", "missing or wrong bearer token (see the MCP button in Revit)", "WWW-Authenticate: Bearer\r\n");

            switch (req.Method)
            {
                case "POST": break;
                case "DELETE": return (200, "text/plain", "", null);                 // no sessions: nothing to end
                case "GET": return (405, "text/plain", "no server-initiated stream", "Allow: POST, DELETE\r\n");
                default: return (405, "text/plain", "", "Allow: POST, DELETE\r\n");
            }

            JsonNode node;
            try { node = JsonNode.Parse(Encoding.UTF8.GetString(req.Body)); }
            catch (Exception ex) { return (200, "application/json", Error(null, -32700, "parse error: " + ex.Message).ToJsonString(), null); }

            var msg = node as JsonObject;
            if (msg == null)
                return (200, "application/json", Error(null, -32600, node is JsonArray ? "batches are not supported" : "invalid request").ToJsonString(), null);

            // notifications and client responses get no body
            if (msg["id"] == null || msg["method"] == null) return (202, "text/plain", "", null);

            var resp = await Dispatch(msg);
            return (200, "application/json", resp.ToJsonString(), null);
        }

        private static bool Authorized(string header)
        {
            var tok = _token;
            if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(tok)) return false;
            const string prefix = "Bearer ";
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var given = Encoding.UTF8.GetBytes(header.Substring(prefix.Length).Trim());
            var want = Encoding.UTF8.GetBytes(tok);
            return given.Length == want.Length && CryptographicOperations.FixedTimeEquals(given, want);
        }

        private static JsonObject Error(JsonNode id, int code, string message) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };

        private static JsonObject Result(JsonNode id, JsonNode result) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result
        };

        private static async Task<JsonObject> Dispatch(JsonObject msg)
        {
            var id = msg["id"];
            string method = null;
            try { method = msg["method"]?.GetValue<string>(); } catch { }
            var prm = msg["params"] as JsonObject ?? new JsonObject();

            switch (method)
            {
                case "initialize":
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "RevitGAD", ["version"] = Config.Version },
                        ["instructions"] = Instructions
                    });

                case "ping":
                    return Result(id, new JsonObject());

                case "revitgad/status":
                    return Result(id, new JsonObject {
                        ["version"] = Config.Version, ["chat_busy"] = ChatBusy,
                        ["call_in_flight"] = CallInFlight, ["active_tool"] = _activeTool,
                        ["waiting_for_main_thread"] = WaitingForHost?.Invoke() == true,
                        ["elapsed_ms"] = CallInFlight ? Environment.TickCount64 - Interlocked.Read(ref _activeSince) : 0
                    });

                case "tools/list":
                    return Result(id, new JsonObject { ["tools"] = _tools.DeepClone() });

                case "tools/call":
                    return await CallTool(id, prm);

                default:
                    return Error(id, -32601, "method not found: " + method);
            }
        }

        private const string Instructions = "Use get_context for the current project token. Supply that token for each edit. Coordinates and lengths are metres. Writes require Revit confirmation by default.";

        private static async Task<JsonObject> CallTool(JsonNode id, JsonObject prm)
        {
            string name = null;
            try { name = prm["name"]?.GetValue<string>(); } catch { }
            if (string.IsNullOrEmpty(name) || !Known(name)) return Error(id, -32602, "unknown tool: " + name);
            var args = prm["arguments"] as JsonObject ?? new JsonObject();

            if (ChatBusy)
                return ToolResult(id, "Error: RevitGAD is answering a question in the Revit chat - retry when that turn finishes.", true);

            // Do not accumulate stale requests behind a hung tool. In particular, a
            // client timeout must not leave a write queued for surprising execution later.
            if (!await _gate.WaitAsync(0))
                return ToolResult(id, "Error: another MCP call is in progress (" + _activeTool + "). No tool was queued. Check revitgad/status before retrying.", true);
            Interlocked.Increment(ref _inFlight);
            _activeTool = name;
            Interlocked.Exchange(ref _activeSince, Environment.TickCount64);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string text; bool err;
            try
            {
                if (ChatBusy) { text = "Error: RevitGAD chat is busy - retry later."; err = true; }
                else
                {
                    var input = (JsonObject)args.DeepClone();
                    var execute = ExecuteTool ?? throw new InvalidOperationException("Revit is unavailable.");
                    text = await execute(name, input, _cts?.Token ?? new CancellationToken(true));
                    err = text.StartsWith("Error:", StringComparison.Ordinal);
                    if (text != null && text.Length > MaxResultChars)
                        text = text.Substring(0, MaxResultChars) + "\n…[truncated: result too large; ask for a narrower query]";
                }
            }
            catch (Exception ex) { text = "Error: " + ex.Message; err = true; }
            finally
            {
                _activeTool = null;
                Interlocked.Decrement(ref _inFlight);
                _gate.Release();
            }

            long ms = clock.ElapsedMilliseconds;
            Log("MCP: " + name + (err ? " failed" : " ok") + " (" + ms + " ms)");
            return ToolResult(id, text ?? "", err);
        }

        private static JsonObject ToolResult(JsonNode id, string text, bool isError)
        {
            var r = new JsonObject
            {
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } }
            };
            if (isError) r["isError"] = true;
            return Result(id, r);
        }

        private static bool Known(string name)
        {
            foreach (var t in _tools)
                if (string.Equals((string)t["name"], name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static JsonArray BuildTools()
        {
            var result = new JsonArray();
            foreach (JsonObject tool in ToolCatalog.Schemas()) result.Add(ToMcp(tool));
            return result;
        }

        /// <summary>Anthropic tool schema → MCP tool description (same JSON Schema, different key, plus hints).</summary>
        private static JsonObject ToMcp(JsonObject t)
        {
            string name = (string)t["name"];
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = (string)t["description"],
                ["inputSchema"] = t["input_schema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" },
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = !ToolCatalog.IsWrite(name),
                    ["destructiveHint"] = ToolCatalog.IsWrite(name),
                    ["openWorldHint"] = false
                }
            };
        }

        // ---------------------------------------------------------------- helpers

        private static string Str(JsonObject o, string k)
        {
            var n = o?[k];
            try { return n == null ? null : n.GetValue<string>(); } catch { return n?.ToString(); }
        }

        private static void Log(string text) => System.Diagnostics.Trace.WriteLine(text);
    }
}
