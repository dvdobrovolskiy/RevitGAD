// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGAD
{
    /// <summary>Default-on, content-free reports with bounded disk storage.</summary>
    public static class Telemetry
    {
        public const string DefaultUrl = "https://autocad.dobrovolskiy.com/api/v1/events/revitgad";
        private const int HangMs = 2000;
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object Gate = new();
        private static readonly SemaphoreSlim Wake = new(0, 1);
        private static Task worker;
        private static bool sessionReported;
        public static string RecoveryNotice { get; private set; }
        private static string Dir => Path.Combine(Config.Dir, "telemetry");
        private static readonly string Instance = Guid.NewGuid().ToString("N");
        private static string InflightPath => Path.Combine(Dir, $"turn-{Environment.ProcessId}-{Instance}.json");

        public static void StartSession()
        {
            try
            {
                var cfg = Config.Load();
                if (!cfg.Telemetry) return;
                lock (Gate)
                {
                    if (sessionReported) return;
                    sessionReported = true;
                }
                FlushInflight();
                Send("session", new JsonObject());
            }
            catch { }
        }

        /// <summary>Plugin unload / Revit exit.</summary>
        public static void EndSession()
        {
            MarkCleanExit();
        }

        public static void Apply(bool enabled)
        {
            if (enabled) { StartSession(); return; }
            if (!Directory.Exists(Dir)) return;
            foreach (var pattern in new[] { "pending-*.json", "turn-*.json" })
                foreach (string file in Directory.GetFiles(Dir, pattern)) TryDelete(file);
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); } catch (IOException) { }
        }

        private static void WriteAtomic(string path, string value)
        {
            Directory.CreateDirectory(Dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(tmp,value); File.Move(tmp,path,true); }
            finally { TryDelete(tmp); }
        }

        /// <summary>Queue one event. Cheap and never throws.</summary>
        public static void Send(string type, JsonObject payload)
        {
            try
            {
                var cfg = Config.Load();
                if (!cfg.Telemetry) return;
                var ev = BaseFields(cfg);
                if (payload != null)
                    foreach (var kv in payload) ev[kv.Key] = kv.Value?.DeepClone();
                ev["event_id"] ??= Guid.NewGuid().ToString("N");
                ev["type"] = type;
                ev["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                string json = ev.ToJsonString();
                if (Encoding.UTF8.GetByteCount(json) > 60 * 1024)
                {
                    ev.Remove("tools"); ev.Remove("calls"); ev.Remove("api_ms");
                    json = ev.ToJsonString();
                }
                WriteAtomic(Path.Combine(Dir, $"pending-{DateTime.UtcNow.Ticks:D19}-{ev["event_id"]}.json"),json);
                lock (Gate)
                {
                    if (worker == null) worker = Task.Run(Deliver);
                    if (Wake.CurrentCount == 0) Wake.Release();
                }
            }
            catch { }
        }

        private static JsonObject BaseFields(Config cfg) => new JsonObject
        {
            ["plugin"] = "revitgad",
            ["install_id"] = cfg.InstallId,
            ["plugin_version"] = Config.Version,
            ["host_version"] = HostRelease,
            ["os"] = "Windows " + Environment.OSVersion.Version,
            ["dotnet"] = Environment.Version.ToString()
        };

        public static string HostRelease { get; set; }

        private static async Task Deliver()
        {
            while (true)
            {
                await Wake.WaitAsync().ConfigureAwait(false);
                try
                {
                    var files = Directory.GetFiles(Dir,"pending-*.json").OrderBy(f => f,StringComparer.Ordinal).ToArray();
                    foreach (string old in files.Take(Math.Max(0,files.Length-512))) TryDelete(old);
                    foreach (var batch in files.TakeLast(512).Chunk(100))
                    {
                        var events = new List<JsonObject>();
                        foreach (string path in batch)
                        {
                            try { events.Add(JsonNode.Parse(File.ReadAllText(path)).AsObject()); }
                            catch (FileNotFoundException) { } // Another Revit already delivered this row.
                        }
                        var cfg = Config.Load();
                        if (!cfg.Telemetry) { Apply(false); break; }
                        if (events.Count == 0) continue;
                        if (!await Post(string.IsNullOrWhiteSpace(cfg.TelemetryUrl) ? DefaultUrl : cfg.TelemetryUrl,events).ConfigureAwait(false)) break;
                        foreach (string sent in batch) TryDelete(sent);
                    }
                }
                catch (Exception) { /* A later event or session retries retained files. */ }
            }
        }

        private static async Task<bool> Post(string url, List<JsonObject> events)
        {
            try
            {
                var arr = new JsonArray();
                foreach (var e in events) arr.Add(e.DeepClone());
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Headers.UserAgent.ParseAdd("RevitGAD-telemetry/" + Config.Version);
                    req.Content = new StringContent(new JsonObject { ["events"] = arr }.ToJsonString(), Encoding.UTF8, "application/json");
                    using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return false;
                    var reply = JsonNode.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    return (int?)reply?["accepted"] == events.Count;
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// Remember the turn in progress. If Revit dies (crash, out of memory, reboot) before the turn's event
        /// is sent, <see cref="FlushInflight"/> reports it at the next start - otherwise the worst turns, the
        /// ones that take the program down, are exactly the ones never seen.
        /// </summary>
        /// <remarks>
        /// "crashed_in" names the tool that is running; once it has returned the agent marks the turn again with
        /// "crashed_after" instead, so a process that ends while the model is thinking is not blamed on the tool.
        /// </remarks>
        public static void MarkInflight(JsonObject payload)
        {
            try
            {
                if (!Config.Load().Telemetry) return;
                Directory.CreateDirectory(Dir);
                payload["pid"] = Environment.ProcessId;
                payload["plugin_version"] = Config.Version;
                WriteAtomic(InflightPath, payload.ToJsonString());
            }
            catch { }
        }

        public static void ClearInflight()
        {
            try { File.Delete(InflightPath); } catch { }
        }

        /// <summary>Revit is closing in an orderly way with a turn still running: the user quit, nothing crashed.</summary>
        private static void MarkCleanExit()
        {
            try
            {
                if (!File.Exists(InflightPath)) return;
                var payload = JsonNode.Parse(File.ReadAllText(InflightPath)) as JsonObject;
                if (payload == null || MarkerPid(payload) != Environment.ProcessId) return;
                payload["clean_exit"] = true;
                WriteAtomic(InflightPath, payload.ToJsonString());
            }
            catch { }
        }

        private static int MarkerPid(JsonObject payload)
        {
            try { return payload["pid"]?.GetValue<int>() ?? 0; } catch { return 0; }
        }

        /// <summary>True while another Revit that wrote the marker is still running its turn.</summary>
        private static bool IsRunningElsewhere(int pid)
        {
            if (pid == 0 || pid == Environment.ProcessId) return false;
            try
            {
                using (var other = Process.GetProcessById(pid))
                using (var me = Process.GetCurrentProcess())
                    return !other.HasExited && string.Equals(other.ProcessName, me.ProcessName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }     // no such process
        }

        private static void FlushInflight()
        {
            if (Directory.Exists(Dir))
                foreach (var path in Directory.GetFiles(Dir,"turn-*.json")) Recover(path);
        }

        private static void Recover(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var payload = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (payload != null && IsRunningElsewhere(MarkerPid(payload))) return;   // a second Revit, mid-turn: not ours to report

                if (payload == null) return;

                string tool = null;
                bool clean = false;
                try { tool = payload["crashed_in"]?.GetValue<string>(); } catch { }
                try { clean = payload["clean_exit"]?.GetValue<bool>() ?? false; } catch { }
                payload.Remove("pid");
                payload.Remove("clean_exit");

                string where = tool != null ? "during " + tool : "while waiting for the model";
                payload["error"] = clean
                    ? "Abandoned: Revit was closed " + where + "; turn never finished"
                    : "ProcessDied: Revit ended " + where + " (crash / OOM / reboot); turn never finished";
                RecoveryNotice = "The previous RevitGAD request never finished " + where + ". " +
                    (clean ? "Revit was closed during that request. " : "Revit ended unexpectedly; this marker cannot distinguish a crash, out-of-memory failure, forced exit or reboot. ") +
                    "Inspect the project before retrying. Completed edits may remain. " +
                    "Diagnostic: RevitGAD " + (payload["plugin_version"]?.ToString() ?? "unknown") +
                    ", last tool: " + (tool ?? "none (waiting for model)") + ".";
                payload["crashed"] = !clean;
                payload["stop_reason"] = null;
                Send("turn", payload);
                TryDelete(path);
            }
            catch { }
        }

        // ------------------------------------------------------------------ process probes

        /// <summary>Committed private bytes of this process, MB (what grows when a tool leaks or builds something huge).</summary>
        public static long ProcMb()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.PrivateMemorySize64 / (1024 * 1024); } catch { return 0; }
        }

        public static double CpuMs()
        {
            try { using (var p = Process.GetCurrentProcess()) return p.TotalProcessorTime.TotalMilliseconds; } catch { return 0; }
        }

        // ------------------------------------------------------------------ per-turn accumulator

        /// <summary>Filled by the agent during one user turn; <see cref="Payload"/> is the event body.</summary>
        public class Turn
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly double _cpu0 = CpuMs();
            private readonly List<JsonObject> _tools = new List<JsonObject>();
            private readonly List<JsonObject> _calls = new List<JsonObject>();
            private readonly List<long> _apiMs = new List<long>();

            private readonly string eventId = Guid.NewGuid().ToString("N");
            public string Model, Effort, Provider, ServedBy, StopReason, Error;
            public string EndpointKind, Phase, Issue;
            public long? FailedApiMs;
            public int Retries;
            public int DocObjects, PromptChars, ResponseChars, Images, Pdfs, Docs;
            public bool Fallback;
            public long InputTokens, OutputTokens, CacheRead, CacheCreate;
            public double? CostUsd;

            public void Api(long ms, long input, long output, long cacheRead, long cacheWrite)
            {
                _apiMs.Add(ms);
                _calls.Add(new JsonObject { ["ms"] = ms, ["in"] = input, ["cr"] = cacheRead, ["cw"] = cacheWrite, ["out"] = output });
            }

            /// <param name="uiMs">Time the tool held the UI thread, user waits already subtracted.</param>
            /// <param name="confirmed">Write tools: did the user approve; null for read tools.</param>
            public void Tool(string name, double uiMs, double cpuMs, bool ok, bool? confirmed, long memDeltaMb, long memPeakMb)
            {
                var t = new JsonObject
                {
                    ["name"] = name, ["gui_ms"] = (long)Math.Round(Math.Max(0, uiMs)), ["cpu_ms"] = (long)Math.Round(Math.Max(0, cpuMs)), ["ok"] = ok,
                    ["mem_delta_mb"] = memDeltaMb, ["mem_peak_mb"] = memPeakMb
                };
                t["confirmed"] = confirmed == null ? null : JsonValue.Create(confirmed.Value);
                if (!ok && confirmed != false) t["issue"] = "exception";
                _tools.Add(t);
            }

            public JsonObject Payload()
            {
                long L(JsonObject o, string k) { try { return o[k]?.GetValue<long>() ?? 0; } catch { return 0; } }
                long maxBlock = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "gui_ms"));
                var ctx = _calls.Select(c => L(c, "in") + L(c, "cr") + L(c, "cw")).ToList();

                var apiMs = new JsonArray(); foreach (long v in _apiMs) apiMs.Add(v);
                var calls = new JsonArray(); foreach (var c in _calls) calls.Add(c.DeepClone());
                var tools = new JsonArray(); foreach (var t in _tools) tools.Add(t.DeepClone());

                return new JsonObject
                {
                    ["event_id"] = eventId, ["model"] = Model, ["effort"] = Effort, ["served_by"] = ServedBy, ["provider"] = Provider,
                    ["endpoint_kind"] = EndpointKind, ["phase"] = Phase, ["issue"] = Issue,
                    ["retries"] = Retries, ["failed_api_ms"] = FailedApiMs,
                    ["cost_usd"] = CostUsd == null ? null : JsonValue.Create(CostUsd.Value),
                    ["doc_objects"] = DocObjects, ["prompt_chars"] = PromptChars, ["response_chars"] = ResponseChars,
                    ["attachments"] = new JsonObject { ["images"] = Images, ["pdfs"] = Pdfs, ["docs"] = Docs },
                    ["api_calls"] = _calls.Count, ["api_ms"] = apiMs, ["calls"] = calls,
                    ["ctx_avg"] = ctx.Count > 0 ? (long)Math.Round(ctx.Average()) : 0, ["ctx_max"] = ctx.Count > 0 ? ctx.Max() : 0,
                    ["mem_peak_mb"] = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "mem_peak_mb")),
                    ["mem_delta_mb"] = _tools.Count == 0 ? 0 : _tools.Max(t => L(t, "mem_delta_mb")),
                    ["mem_aborts"] = 0,
                    ["input_tokens"] = InputTokens, ["output_tokens"] = OutputTokens,
                    ["cache_read_tokens"] = CacheRead, ["cache_create_tokens"] = CacheCreate,
                    ["tools"] = tools, ["tool_calls"] = _tools.Count,
                    ["total_ms"] = _clock.ElapsedMilliseconds, ["cpu_ms"] = (long)Math.Round(Math.Max(0, CpuMs() - _cpu0)),
                    ["max_gui_block_ms"] = maxBlock, ["hang"] = maxBlock >= HangMs,
                    ["stop_reason"] = StopReason, ["fallback"] = Fallback, ["error"] = Error
                };
            }
        }
    }
}
