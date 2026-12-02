// Sampler.cs - reads one snapshot of one NVIDIA card's use: card stats (nvidia-smi), per-app memory and
// busy % plus work type (Windows GPU counters via raw WMI classes), what Ollama is doing right now
// (the llama-server runner's /slots), who asked it (TCP table -> owning process, then the Claude
// session from an optional logger's callers\<pid>.json marker), and the ComfyUI queue.
// WHY raw WMI: Get-Counter / formatted classes take 20-100 s for 1000+ engine instances; raw ~0.3 s.
// WHY pair LUID by memory: Windows names GPUs by LUID, nvidia-smi by index; no cheap direct link.
// WHY GetExtendedTcpTable: it gives the owning pid (so we can name the caller and skip ourselves);
//   Get-NetTCPConnection takes ~2.4 s.
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GpuMonitor;

public record Card(int Index, string Name, int Util, int MemUsed, int MemTotal, int Temp, string Power,
                   string PowerLimit, string Fan, int SmClock, int SmClockMax);
public record AppRow(string App, double MemMB, double Busy, int Procs);
public record OllamaModel(string Name, double VramGB, DateTime? Expires) { public string Digest { get; init; } = ""; }
/// <summary>One llama-server runner's current job.</summary>
public record RunnerJob(string Model, string Phase, int Done, int Total, double Rate, string? Caller);
public record Snapshot(Card? Card, List<AppRow> Apps, Dictionary<string, double> WorkTypes,
                       List<OllamaModel>? Models, List<RunnerJob> Jobs, List<string> Callers,
                       int? ComfyRunning, int? ComfyPending, List<SessionRow> Sessions, string? Error);
/// <summary>A Claude session's local-model use today: tokens in + out from an optional logger's usage file.</summary>
public record SessionRow(string Name, long TokensIn, long TokensOut, long Tokens, double Pct, bool Running,
                         int Calls, string Last, string Tip);

public sealed class Sampler
{
    const string NvidiaSmi = @"C:\Windows\System32\nvidia-smi.exe";
    const int OllamaPort = 11434;
    readonly string _gpuName;
    readonly int _selfPid = Environment.ProcessId;
    readonly Dictionary<string, (ulong Val, ulong Ts)> _prevEngine = new();
    readonly Dictionary<int, (string Label, string Caller, string SessionId)> _procs = new();
    readonly Dictionary<int, (int Task, int Count, DateTime At, double Rate)> _prevSlot = new();   // key = runner port
    List<(int Port, string Digest)> _runners = new();
    DateTime _runnersAt = DateTime.MinValue;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(1) };

    static readonly Regex PidLuid = new(@"^pid_(\d+)_(luid_0x[0-9a-f]+_0x[0-9a-f]+)", RegexOptions.IgnoreCase);
    static readonly Regex Engine = new(@"^pid_(\d+)_(luid_0x[0-9a-f]+_0x[0-9a-f]+)_phys_\d+_eng_\d+_engtype_(.+)$", RegexOptions.IgnoreCase);
    static readonly Regex Luid = new(@"(luid_0x[0-9a-f]+_0x[0-9a-f]+)", RegexOptions.IgnoreCase);

    /// <param name="gpuName">Part of the card's name, to pick one of several; empty = the card with the most memory.</param>
    public Sampler(string gpuName = "") => _gpuName = gpuName;

    public async Task<Snapshot> TakeAsync()
    {
        try
        {
            var cards = ReadCards();
            var luidMap = MapLuids(cards);
            var card = cards.Where(c => c.Name.Contains(_gpuName, StringComparison.OrdinalIgnoreCase)).MaxBy(c => c.MemTotal);
            var (apps, work) = ReadApps(luidMap, card?.Index ?? -1);

            var models = await ReadOllamaAsync();
            var callerPids = OllamaCallerPids();
            UpdateProcs(callerPids);
            callerPids.RemoveAll(p => _procs[p].Label == "GpuMonitor");   // another monitor window polling
            var callers = callerPids.Select(p => ClaudeSession(p) ?? _procs[p].Caller).ToList();
            var jobs = models is null ? new List<RunnerJob>() : await ReadJobsAsync(models, callers, callerPids);
            var (cr, cp) = await ReadComfyAsync();
            var live = callerPids.Select(p => SessionIdOf(p).Sid).Where(x => x != "").ToHashSet();
            return new Snapshot(card, apps, work, models, jobs, callers, cr, cp, ReadSessions(live), null);
        }
        catch (Exception ex)
        {
            return new Snapshot(null, new(), new(), null, new(), new(), null, null, new(), ex.Message);
        }
    }

    // ---------- card ----------
    static List<Card> ReadCards()
    {
        var psi = new ProcessStartInfo(NvidiaSmi,
            "--query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw,power.limit,fan.speed,clocks.sm,clocks.max.sm --format=csv,noheader,nounits")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        if (!System.IO.File.Exists(NvidiaSmi)) throw new FileNotFoundException($"nvidia-smi was not found at {NvidiaSmi}. It is installed with the NVIDIA driver.");
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(3000);
        var list = new List<Card>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split(',').Select(s => s.Trim()).ToArray();
            if (f.Length < 11) continue;
            list.Add(new Card(Int(f[0]), f[1], Int(f[2]), Int(f[3]), Int(f[4]), Int(f[5]), f[6], f[7], f[8], Int(f[9]), Int(f[10])));
        }
        return list;
    }

    static int Int(string s) => int.TryParse(s, out var v) ? v : 0;

    static IEnumerable<ManagementBaseObject> Wmi(string query)
    {
        using var s = new ManagementObjectSearcher(@"root\cimv2", query);
        foreach (var o in s.Get()) yield return o;
    }

    static Dictionary<string, Card> MapLuids(List<Card> cards)
    {
        var map = new Dictionary<string, Card>(StringComparer.OrdinalIgnoreCase);
        var free = new List<Card>(cards);
        var adapters = Wmi("SELECT Name, DedicatedUsage FROM Win32_PerfRawData_GPUPerformanceCounters_GPUAdapterMemory")
            .Select(o => (Name: (string)o["Name"], Used: Convert.ToUInt64(o["DedicatedUsage"])))
            .Where(a => a.Used > 0).OrderByDescending(a => a.Used).ToList();
        foreach (var a in adapters)
        {
            if (free.Count == 0) break;
            var m = Luid.Match(a.Name);
            if (!m.Success) continue;
            double mb = a.Used / 1048576.0;
            var best = free.OrderBy(c => Math.Abs(c.MemUsed - mb)).First();
            map[m.Groups[1].Value] = best;
            free.Remove(best);
        }
        return map;
    }

    // ---------- apps + work type ----------
    (List<AppRow>, Dictionary<string, double>) ReadApps(Dictionary<string, Card> luidMap, int gpu)
    {
        var mem = new Dictionary<(int, string), double>();
        var eng = new Dictionary<(int, string), Dictionary<string, double>>();

        foreach (var o in Wmi("SELECT Name, DedicatedUsage FROM Win32_PerfRawData_GPUPerformanceCounters_GPUProcessMemory"))
        {
            var m = PidLuid.Match((string)o["Name"]);
            if (!m.Success) continue;
            var k = (int.Parse(m.Groups[1].Value), m.Groups[2].Value.ToLowerInvariant());
            mem[k] = mem.GetValueOrDefault(k) + Convert.ToUInt64(o["DedicatedUsage"]) / 1048576.0;
        }

        foreach (var o in Wmi("SELECT Name, UtilizationPercentage, Timestamp_Sys100NS FROM Win32_PerfRawData_GPUPerformanceCounters_GPUEngine"))
        {
            var name = (string)o["Name"];
            ulong val = Convert.ToUInt64(o["UtilizationPercentage"]), ts = Convert.ToUInt64(o["Timestamp_Sys100NS"]);
            var had = _prevEngine.TryGetValue(name, out var prev);
            _prevEngine[name] = (val, ts);
            if (!had || ts <= prev.Ts || val < prev.Val) continue;
            double busy = 100.0 * (val - prev.Val) / (ts - prev.Ts);
            if (busy <= 0) continue;
            var m = Engine.Match(name);
            if (!m.Success) continue;
            var k = (int.Parse(m.Groups[1].Value), m.Groups[2].Value.ToLowerInvariant());
            if (!eng.TryGetValue(k, out var types)) eng[k] = types = new();
            types[m.Groups[3].Value] = types.GetValueOrDefault(m.Groups[3].Value) + busy;
        }

        var keys = mem.Keys.Union(eng.Keys).Where(k => luidMap.TryGetValue(k.Item2, out var c) && c.Index == gpu).ToList();
        UpdateProcs(keys.Select(k => k.Item1).Distinct());

        // Work type on this GPU: total busy per engine type across all apps.
        var work = new Dictionary<string, double>();
        foreach (var k in keys)
            if (eng.TryGetValue(k, out var t))
                foreach (var (type, v) in t)
                    work[EngineLabel(type)] = Math.Min(100, work.GetValueOrDefault(EngineLabel(type)) + v);

        // Group pids into app labels. Busy = busiest engine type (as Task Manager shows it).
        var grouped = new Dictionary<string, (double Mem, double Busy, int Procs)>();
        foreach (var k in keys)
        {
            double busy = eng.TryGetValue(k, out var t) && t.Count > 0 ? t.Values.Max() : 0;
            var label = _procs[k.Item1].Label;
            var cur = grouped.GetValueOrDefault(label);
            grouped[label] = (cur.Mem + mem.GetValueOrDefault(k), cur.Busy + busy, cur.Procs + 1);
        }
        var apps = grouped.Where(kv => kv.Value.Mem >= 1 || kv.Value.Busy >= 1)
            .Select(kv => new AppRow(kv.Key, kv.Value.Mem, Math.Min(100, kv.Value.Busy), kv.Value.Procs))
            .OrderByDescending(r => r.MemMB).ToList();
        return (apps, work);
    }

    // CUDA work is reported on the "3D" engine under Windows WDDM.
    static string EngineLabel(string t) => t.ToLowerInvariant() switch
    {
        "3d" => "3D / CUDA",
        var s when s.StartsWith("compute") => "Compute",
        "copy" => "Memory copy",
        var s when s.StartsWith("videodecode") => "Video decode",
        var s when s.StartsWith("videoencode") => "Video encode",
        _ => t,
    };

    // ---------- process names ----------
    void UpdateProcs(IEnumerable<int> pids)
    {
        var missing = pids.Where(p => !_procs.ContainsKey(p)).ToList();
        if (missing.Count == 0) return;
        var all = new Dictionary<int, (string Name, string Path, string Cmd, int Parent)>();
        foreach (var o in Wmi("SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process"))
            all[Convert.ToInt32(o["ProcessId"])] = ((string?)o["Name"] ?? "", (string?)o["ExecutablePath"] ?? "",
                                                    (string?)o["CommandLine"] ?? "", Convert.ToInt32(o["ParentProcessId"]));
        foreach (var pid in missing)
            _procs[pid] = all.TryGetValue(pid, out var p)
                ? (Label(p.Name, $"{p.Path} {p.Cmd}"), Caller(p.Name, p.Cmd), ClaudeSessionId(pid, all))
                : ($"pid {pid} (ended)", $"pid {pid}", "");
    }

    // An MCP server (python server.py, often under a venv launcher) runs as a child of its session's
    // claude.exe, whose command line carries --resume=<session id> (or --session-id <id>).
    static readonly Regex SessionArg = new(@"--(?:resume|session-id)[= ]([0-9a-f]{8}-[0-9a-f-]{27})", RegexOptions.IgnoreCase);

    static string ClaudeSessionId(int pid, Dictionary<int, (string Name, string Path, string Cmd, int Parent)> all)
    {
        for (int i = 0, cur = pid; i < 6 && all.TryGetValue(cur, out var p); i++, cur = p.Parent)
            if (p.Name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
                return SessionArg.Match(p.Cmd) is { Success: true } m ? m.Groups[1].Value : "";
        return "";
    }

    static string Label(string exe, string cmd)
    {
        bool Has(string s) => cmd.Contains(s, StringComparison.OrdinalIgnoreCase);
        bool Is(string s) => exe.Equals(s, StringComparison.OrdinalIgnoreCase);
        if (Has("ollama") || Has("llama-server")) return "Ollama";
        if (Has("ComfyUI")) return "ComfyUI";
        if (Is("msedge.exe") || Is("msedgewebview2.exe")) return "Edge / WebView";
        if (Is("claude.exe")) return "Claude app";
        if (Is("ms-teams.exe")) return "Teams";
        if (Is("dwm.exe")) return "Windows desktop";
        if (Is("vmwp.exe")) return "Hyper-V / Docker VM";
        return System.IO.Path.GetFileNameWithoutExtension(exe);
    }

    // "C:\Python\python.exe -I tools/batch.py run --task one --out ..." -> "python batch.py run --task one"
    static string Caller(string exe, string cmd)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(exe);
        var parts = Regex.Matches(cmd, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).Skip(1).ToList();
        var shown = new List<string> { name };
        foreach (var p in parts)
        {
            if (shown.Count == 1 && p.StartsWith('-')) continue;           // interpreter flags like -I, -u
            if (p is "--out" or "-o") break;                               // output paths are noise
            shown.Add(p.Contains('\\') || p.Contains('/') ? System.IO.Path.GetFileName(p.TrimEnd('\\', '/')) : p);
            if (shown.Count >= 5) break;
        }
        var s = string.Join(' ', shown);
        return s.Length > 60 ? s[..59] + "…" : s;
    }

    // ---------- Ollama ----------
    async Task<List<OllamaModel>?> ReadOllamaAsync()
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync($"http://127.0.0.1:{OllamaPort}/api/ps"));
            var list = new List<OllamaModel>();
            foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
            {
                DateTime? exp = m.TryGetProperty("expires_at", out var e) && DateTime.TryParse(e.GetString(), out var d) ? d : null;
                double vram = m.TryGetProperty("size_vram", out var v) ? v.GetDouble() / 1073741824.0 : 0;
                list.Add(new OllamaModel(m.GetProperty("name").GetString() ?? "?", vram, exp)
                    { Digest = m.TryGetProperty("digest", out var dg) ? dg.GetString() ?? "" : "" });
            }
            return list;
        }
        catch { return null; }   // Ollama not running
    }

    /// <summary>Ask Ollama to drop a model from memory now (keep_alive 0). True when Ollama accepted it.</summary>
    public async Task<bool> UnloadAsync(string model)
    {
        try
        {
            var body = JsonSerializer.Serialize(new { model, keep_alive = 0 });
            using var slow = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };   // unloading a big model can take a moment
            using var res = await slow.PostAsync($"http://127.0.0.1:{OllamaPort}/api/generate",
                new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // Each loaded model is a llama-server.exe with --port N and the model blob sha256-<digest> on its command line.
    void RefreshRunners()
    {
        if (DateTime.Now - _runnersAt < TimeSpan.FromSeconds(10)) return;
        _runnersAt = DateTime.Now;
        _runners = Wmi("SELECT CommandLine FROM Win32_Process WHERE Name='llama-server.exe'")
            .Select(o => (string?)o["CommandLine"] ?? "")
            .Select(c => (Port: Int(Regex.Match(c, @"--port (\d+)").Groups[1].Value),
                          Digest: Regex.Match(c, @"sha256-([0-9a-f]+)").Groups[1].Value))
            .Where(r => r.Port > 0).ToList();
    }

    async Task<List<RunnerJob>> ReadJobsAsync(List<OllamaModel> models, List<string> callers, List<int> callerPids)
    {
        RefreshRunners();
        var jobs = new List<RunnerJob>();
        var seen = new HashSet<int>();
        foreach (var (port, digest) in _runners)
        {
            JsonElement slot;
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync($"http://127.0.0.1:{port}/slots"));
                slot = doc.RootElement[0].Clone();
            }
            catch { _runnersAt = DateTime.MinValue; continue; }   // runner gone or restarted: re-scan next time
            seen.Add(port);

            var model = models.FirstOrDefault(m => m.Digest.Length > 0 && digest.Length > 0 && m.Digest.StartsWith(digest))?.Name
                        ?? (models.Count == 1 ? models[0].Name : "model");
            if (!slot.GetProperty("is_processing").GetBoolean()) { _prevSlot.Remove(port); FinishJob(port); continue; }

            int task = slot.GetProperty("id_task").GetInt32();
            int total = slot.GetProperty("n_prompt_tokens").GetInt32();
            int read = slot.GetProperty("n_prompt_tokens_processed").GetInt32() + slot.GetProperty("n_prompt_tokens_cache").GetInt32();
            int written = slot.GetProperty("next_token")[0].GetProperty("n_decoded").GetInt32();
            bool writing = written > 0;
            int count = writing ? written : read;

            // Rate from the previous sample of the same task and phase; keep the last rate while a batch runs.
            double rate = 0;
            var now = DateTime.Now;
            if (_prevSlot.TryGetValue(port, out var prev) && prev.Task == task && count >= prev.Count)
            {
                var secs = (now - prev.At).TotalSeconds;
                rate = count > prev.Count && secs > 0 ? (count - prev.Count) / secs : prev.Rate;
            }
            _prevSlot[port] = (task, count, now, rate);

            TrackJob(port, task, model, total, written, callerPids);

            var caller = callers.Count == 1 ? callers[0] : null;
            jobs.Add(writing
                ? new RunnerJob(model, "Writing answer", written, 0, rate, caller)
                : new RunnerJob(model, "Reading prompt", Math.Min(read, total), total, rate, caller));
        }
        foreach (var port in _track.Keys.Where(k => !seen.Contains(k)).ToList()) FinishJob(port);   // runner unloaded
        return jobs;
    }

    // ---------- counting jobs the logger does not log ----------
    // A logger started before token logging (or any other Claude-side caller) writes nothing to
    // usage.jsonl, so its jobs would never count. We watch each job here and, when it ends, log it for
    // the session that asked, but only when exactly one caller was open (otherwise we can't tell whose
    // it was) and that caller never showed a callers\<pid>.json marker (a marker means the logger logs it
    // itself; counting it here too would double it). Output is sampled every 2 s, so the last few
    // tokens of a job can be missed.
    readonly Dictionary<int, (int Task, string Model, int Prompt, int Written, string Sid, bool Countable)> _track = new();

    void TrackJob(int port, int task, string model, int prompt, int written, List<int> callerPids)
    {
        if (_track.TryGetValue(port, out var t) && t.Task != task) { FinishJob(port); t = default; }
        bool fresh = !_track.ContainsKey(port);
        string sid = fresh ? "" : t.Sid;
        bool countable = fresh || t.Countable;
        if (callerPids.Count == 1)
        {
            var (s1, tool) = SessionIdOf(callerPids[0]);
            if (tool != "") countable = false;                              // the logger marker: it logs this call itself
            else if (sid == "") sid = s1;
            else if (s1 != sid) countable = false;                          // caller changed mid-job: unsure whose
        }
        _track[port] = (task, model, Math.Max(prompt, fresh ? 0 : t.Prompt), Math.Max(written, fresh ? 0 : t.Written), sid, countable);
    }

    void FinishJob(int port)
    {
        if (!_track.Remove(port, out var t) || !t.Countable || t.Sid == "" || t.Prompt + t.Written == 0) return;
        try
        {
            Directory.CreateDirectory(DataDir);
            var line = JsonSerializer.Serialize(new
            {
                at = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"), sessionId = t.Sid, tool = "seen by monitor",
                model = t.Model, tokensIn = t.Prompt, tokensOut = t.Written, source = "monitor",
            });
            System.IO.File.AppendAllText(UsageLog, line + "\n");
        }
        catch { }   // log locked: lose this one job rather than crash the sampler
    }

    async Task<(int?, int?)> ReadComfyAsync()
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync("http://127.0.0.1:8188/queue"));
            return (doc.RootElement.GetProperty("queue_running").GetArrayLength(),
                    doc.RootElement.GetProperty("queue_pending").GetArrayLength());
        }
        catch { return (null, null); }   // ComfyUI not running
    }

    // ---------- which Claude session is asking ----------
    // Session id: an optional logger's callers\<pid>.json marker (written while a call runs, also gives the tool),
    // else the parent claude.exe's --resume argument (works for the logger processes started before the
    // marker existed). Name: the session's sidebar title, the last "customTitle" in its transcript
    // ~\.claude\projects\<folder>\<id>.jsonl; else the transcript's working folder; else the short id.
    // The data folder can be shared with a tool that logs its own local-model calls. Default %LOCALAPPDATA%\GpuMonitor;
    // set GPUMONITOR_DATA to move it. Note that a packaged (MSIX) app's AppData writes go to a private copy.
    static readonly string DataDir = Environment.GetEnvironmentVariable("GPUMONITOR_DATA") is { Length: > 0 } d ? d
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GpuMonitor");
    static readonly string CallersDir = System.IO.Path.Combine(DataDir, "callers");
    static readonly string ProjectsDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
    static readonly Regex TitleRx = new("\"customTitle\":\"((?:[^\"\\\\]|\\\\.)*)\"");
    static readonly Regex CwdRx = new("\"cwd\":\"((?:[^\"\\\\]|\\\\.)*)\"");
    readonly Dictionary<string, (string Name, DateTime At)> _sessionNames = new();

    string? ClaudeSession(int pid)
    {
        var (sid, tool) = SessionIdOf(pid);
        if (sid == "") return null;
        var name = SessionName(sid);
        return tool == "" ? name : $"{name} · {tool}";
    }

    (string Sid, string Tool) SessionIdOf(int pid)
    {
        string sid = _procs.TryGetValue(pid, out var pr) ? pr.SessionId : "", tool = "";
        try
        {
            var file = System.IO.Path.Combine(CallersDir, $"{pid}.json");
            if (System.IO.File.Exists(file))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(file));
                var r = doc.RootElement;
                string S(string k) => r.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";
                if (S("sessionId") != "") sid = S("sessionId");
                tool = S("tool");
            }
        }
        catch { }   // half-written or just deleted: use what the process tree gave
        return (sid, tool);
    }

    // ---------- tokens per session today ----------
    // the logger appends one line per finished call to usage.jsonl (session id, tool, model, tokens in/out).
    // Re-read only when the file grows. Sessions with a request open now are listed even with 0 tokens.
    static readonly string UsageLog = System.IO.Path.Combine(DataDir, "usage.jsonl");
    long _usageLen = -1;
    string _usageDay = "";
    Dictionary<string, (long In, long Out, int Calls, string Last)> _usage = new();

    List<SessionRow> ReadSessions(HashSet<string> live)
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        try
        {
            var len = System.IO.File.Exists(UsageLog) ? new FileInfo(UsageLog).Length : 0;
            if (len != _usageLen || today != _usageDay)
            {
                var agg = new Dictionary<string, (long In, long Out, int Calls, string Last)>();
                if (len > 0)
                {
                    using var fs = new FileStream(UsageLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var rd = new StreamReader(fs);
                    string? line;
                    while ((line = rd.ReadLine()) is not null)
                    {
                        if (!line.Contains(today)) continue;
                        try
                        {
                            using var d = JsonDocument.Parse(line);
                            var r = d.RootElement;
                            var at = r.GetProperty("at").GetString() ?? "";
                            var sid = r.TryGetProperty("sessionId", out var v) ? v.GetString() ?? "" : "";
                            if (!at.StartsWith(today) || sid == "") continue;
                            long ti = r.GetProperty("tokensIn").GetInt64(), to = r.GetProperty("tokensOut").GetInt64();
                            var cur = agg.GetValueOrDefault(sid);
                            agg[sid] = (cur.In + ti, cur.Out + to, cur.Calls + 1, at.Length >= 16 ? at[11..16] : at);
                        }
                        catch { }   // a torn last line while the logger is writing
                    }
                }
                _usage = agg;
                _usageLen = len;
                _usageDay = today;
            }
        }
        catch { }   // log locked: keep the last totals

        long total = _usage.Values.Sum(u => u.In + u.Out);
        return _usage.Keys.Union(live)
            .Select(sid =>
            {
                var u = _usage.GetValueOrDefault(sid);
                var tip = (u.Calls > 0 ? $"{u.Calls} call(s), last at {u.Last}" : "no finished call today") +
                          (live.Contains(sid) ? " · request open now" : "") + $"\nsession {sid}";
                long t = u.In + u.Out;
                return new SessionRow(SessionName(sid), u.In, u.Out, t, total > 0 ? 100.0 * t / total : 0,
                                      live.Contains(sid), u.Calls, u.Last, tip);
            })
            .OrderByDescending(r => r.Tokens).ThenBy(r => r.Name).ToList();
    }

    string SessionName(string sid)
    {
        if (_sessionNames.TryGetValue(sid, out var c) && DateTime.Now - c.At < TimeSpan.FromSeconds(30)) return c.Name;
        var name = $"Claude session {sid[..8]}";
        try
        {
            var path = Directory.Exists(ProjectsDir)
                ? Directory.EnumerateDirectories(ProjectsDir).Select(d => System.IO.Path.Combine(d, sid + ".jsonl"))
                           .FirstOrDefault(System.IO.File.Exists)
                : null;
            if (path is not null)
            {
                // Titles are re-written often, so the newest is near the end: read the tail first.
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long tail = Math.Min(fs.Length, 4L << 20);
                fs.Seek(-tail, SeekOrigin.End);
                var text = new StreamReader(fs).ReadToEnd();
                var t = TitleRx.Matches(text).LastOrDefault();
                if (t is null && tail < fs.Length)
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    text = new StreamReader(fs).ReadToEnd();
                    t = TitleRx.Matches(text).LastOrDefault();
                }
                if (t is not null) name = Unescape(t.Groups[1].Value);
                else if (CwdRx.Match(text) is { Success: true } w)
                    name = $"Claude session {System.IO.Path.GetFileName(Unescape(w.Groups[1].Value).TrimEnd('\\', '/'))}";
            }
        }
        catch { }   // transcript locked or moved: keep the short id
        _sessionNames[sid] = (name, DateTime.Now);
        return name;
    }

    static string Unescape(string jsonBody)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + jsonBody + "\"") ?? jsonBody; }
        catch { return jsonBody; }
    }

    // ---------- who is calling Ollama ----------
    // Client side of an established connection to 127.0.0.1:11434, excluding this app's own polling.
    List<int> OllamaCallerPids()
    {
        var pids = new List<int>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0) return pids;
            int n = Marshal.ReadInt32(buf);
            var rowPtr = buf + 4;
            int rowSize = Marshal.SizeOf<TcpRow>();
            for (int i = 0; i < n; i++, rowPtr += rowSize)
            {
                var r = Marshal.PtrToStructure<TcpRow>(rowPtr);
                if (r.State != 5) continue;   // ESTABLISHED
                int remotePort = ((int)(r.RemotePort & 0xFF) << 8) | (int)((r.RemotePort >> 8) & 0xFF);
                if (remotePort == OllamaPort && r.Pid != _selfPid) pids.Add((int)r.Pid);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return pids;
    }

    const int AF_INET = 2, TCP_TABLE_OWNER_PID_ALL = 5;

    [StructLayout(LayoutKind.Sequential)]
    struct TcpRow { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, Pid; }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int af, int tableClass, uint reserved);
}
