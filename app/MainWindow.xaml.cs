using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace GpuMonitor;

public partial class MainWindow : Window
{
    // Set GPUMONITOR_GPU to part of a card's name to pick one; otherwise the card with the most memory is shown.
    readonly Sampler _sampler = new(Environment.GetEnvironmentVariable("GPUMONITOR_GPU") ?? "");
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _busy;

    static readonly Brush Green = Frozen("#4CC38A"), Amber = Frozen("#F2B544"), Red = Frozen("#FF6B6B"),
                          Accent = Frozen("#5AA9FF"), Dim = Frozen("#8B919C"), Fg = Frozen("#E6E8EC");

    static Brush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    Tray? _tray;
    bool _exiting;
    Snapshot? _last;

    public MainWindow()
    {
        InitializeComponent();
        _tray = new Tray(ShowFromTray, () => _ = UnloadIdleAsync(), ExitApp);
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        // Close (X) hides to the tray; Exit is in the tray menu.
        Closing += (_, e) => { if (!_exiting) { e.Cancel = true; Hide(); } };
    }

    void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void ExitApp()
    {
        _exiting = true;
        _tray?.Dispose();
        Application.Current.Shutdown();
    }

    static int ToF(int c) => (int)Math.Round(c * 9.0 / 5.0 + 32);

    // ---------- unloading models ----------
    async void UnloadOne(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name }) return;
        var job = _last?.Jobs.Any(j => j.Model == name) == true;
        if (job && MessageBox.Show($"{name} is answering a request right now. Unload it anyway?", "Unload model",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        UnloadNote.Text = $"Unloading {name}…";
        UnloadNote.Text = await _sampler.UnloadAsync(name) ? $"Unloaded {name}." : $"Ollama would not unload {name}.";
        await RefreshAsync();
    }

    void UnloadIdle(object sender, RoutedEventArgs e) => _ = UnloadIdleAsync();

    /// <summary>Unload every loaded model that has no request running (never one that is mid-answer).</summary>
    async Task UnloadIdleAsync()
    {
        var busy = _last?.Jobs.Select(j => j.Model).ToHashSet() ?? new();
        var idle = (_last?.Models ?? new()).Where(m => !busy.Contains(m.Name)).Select(m => m.Name).ToList();
        if (idle.Count == 0) { UnloadNote.Text = "No idle models to unload."; return; }
        UnloadNote.Text = $"Unloading {idle.Count} model(s)…";
        int ok = 0;
        foreach (var n in idle) if (await _sampler.UnloadAsync(n)) ok++;
        UnloadNote.Text = ok == idle.Count ? $"Unloaded {ok} idle model(s)." : $"Unloaded {ok} of {idle.Count}; Ollama refused the rest.";
        await RefreshAsync();
    }

    void TopmostChanged(object sender, RoutedEventArgs e) => Topmost = TopmostBox.IsChecked == true;

    // Busy % history for the sparkline: 60 samples x 2 s = 2 minutes.
    readonly Queue<int> _history = new();
    const int HistoryLen = 60;

    void HistorySizeChanged(object sender, SizeChangedEventArgs e) => DrawHistory();

    void DrawHistory()
    {
        double w = HistoryCanvas.ActualWidth, h = HistoryCanvas.ActualHeight;
        if (w <= 0 || h <= 0 || _history.Count == 0) return;
        var pts = new PointCollection();
        double step = w / (HistoryLen - 1);
        int offset = HistoryLen - _history.Count;      // newest sample sits at the right edge
        int i = 0;
        foreach (var v in _history)
            pts.Add(new Point((offset + i++) * step, h - 2 - (h - 4) * v / 100.0));
        HistoryLine.Points = pts;
        var fill = new PointCollection(pts) { new Point(pts[^1].X, h), new Point(pts[0].X, h) };
        HistoryFill.Points = fill;
    }

    void RenderNow(Snapshot s)
    {
        var job = s.Jobs.FirstOrDefault();
        NowBar.Visibility = Visibility.Collapsed;
        if (job is not null)
        {
            NowTitle.Text = $"Ollama · {job.Model}";
            if (job.Total > 0)
            {
                double pct = 100.0 * job.Done / job.Total;
                NowBar.Visibility = Visibility.Visible;
                NowBar.Value = pct;
                var rate = job.Rate > 0 ? $"  ·  {job.Rate:N0} tokens/s" : "";
                NowDetail.Text = $"{job.Phase}: {job.Done:N0} of {job.Total:N0} tokens ({pct:N0}%){rate}";
            }
            else
            {
                var rate = job.Rate > 0 ? $"  ·  {job.Rate:N1} tokens/s" : "";
                NowDetail.Text = $"{job.Phase}: {job.Done:N0} tokens so far{rate}";
            }
            // One open request: we know who. Several: Ollama doesn't say which one is running, so list them.
            var who = s.Callers.Distinct().ToList();
            NowCaller.Text = job.Caller is not null ? $"Asked by: {job.Caller}"
                           : who.Count > 0 ? $"Asked by one of: {string.Join("  |  ", who)}" : "";
        }
        else
        {
            var top = s.Apps.Where(a => a.Busy >= 5).OrderByDescending(a => a.Busy).FirstOrDefault();
            NowTitle.Text = top is not null ? $"{top.App} is using the GPU"
                          : s.Card is { Util: >= 5 } ? "Busy (no app named)" : "Idle";
            NowDetail.Text = s.Models is { Count: > 0 } ? "Ollama has a model loaded but no request running." : "";
            NowCaller.Text = "";
        }

        var work = s.WorkTypes.Where(kv => kv.Value >= 1).OrderByDescending(kv => kv.Value)
                    .Select(kv => $"{kv.Key} {kv.Value:N0}%").ToList();
        var clock = s.Card is { SmClockMax: > 0 } c ? $"Clock {c.SmClock:N0} of {c.SmClockMax:N0} MHz" : "";
        WorkText.Text = string.Join("   ·   ", new[] { work.Count > 0 ? "Work: " + string.Join(", ", work) : "", clock }.Where(x => x != ""));

        if (s.Card is { } card)
        {
            _history.Enqueue(card.Util);
            while (_history.Count > HistoryLen) _history.Dequeue();
            DrawHistory();
        }
    }

    // Sessions grid. Replacing ItemsSource every 2 s would drop the user's sort, so carry it over.
    // Running sessions (a request open now) get a dot and the accent color.
    void RenderSessions(List<SessionRow> rows)
    {
        var sorts = SessionsGrid.Items.SortDescriptions.ToList();
        var dirs = SessionsGrid.Columns.ToDictionary(c => c, c => c.SortDirection);
        var selected = (SessionsGrid.SelectedItem as SessionView)?.Name;

        var items = rows.Select(r => new SessionView(
            r.Running ? $"● {r.Name}" : r.Name, r.Name, r.Running, r.Calls, r.TokensIn, r.TokensOut,
            r.Tokens, r.Pct, r.Calls > 0 ? r.Last : "",
            $"{r.Name}\nTokens in {r.TokensIn:N0} · out {r.TokensOut:N0}\n{r.Tip}")).ToList();
        SessionsGrid.ItemsSource = items;
        // Nothing to show unless Claude sessions have used the local models today: hide the whole section.
        SessionsHead.Visibility = SessionsPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var sd in sorts) SessionsGrid.Items.SortDescriptions.Add(sd);
        foreach (var (c, d) in dirs) c.SortDirection = d;
        if (selected is not null) SessionsGrid.SelectedItem = items.FirstOrDefault(i => i.Name == selected);

        long total = rows.Sum(r => r.Tokens);
        int calls = rows.Sum(r => r.Calls);
        SessionsNote.Text = rows.Count == 0 ? "No local-model calls from Claude today."
            : $"Today: {total:N0} tokens in {calls} call(s) from {rows.Count(r => r.Calls > 0)} session(s)."
              + (rows.Any(r => r.Running) ? "   ● = request open now" : "")
              + (rows.Any(r => r.Running && r.Calls == 0) ? " (0 until its first call finishes)" : "");
    }

    async Task RefreshAsync()
    {
        if (_busy) return;          // never stack samples if one runs long
        _busy = true;
        try
        {
            var s = await Task.Run(_sampler.TakeAsync);
            Render(s);
        }
        finally { _busy = false; }
    }

    void Render(Snapshot s)
    {
        _last = s;
        _tray?.Update(s.Card?.Name.Replace("NVIDIA GeForce ", "") ?? "", s.Card is { } tc ? ToF(tc.Temp) : null, s.Card?.Util ?? 0, s.Card?.MemUsed ?? 0,
                      s.Card?.MemTotal ?? 0, s.Models?.Count ?? 0);
        UnloadIdleBtn.Visibility = s.Models is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = s.Error ?? "";
        UpdatedText.Text = $"updated {DateTime.Now:HH:mm:ss}";

        if (s.Card is { } c)
        {
            CardName.Text = c.Name.Replace("NVIDIA GeForce ", "");
            Title = $"GPU Monitor - {CardName.Text}";
            TempText.Text = $"{ToF(c.Temp)}°";
            TempText.Foreground = c.Temp >= 80 ? Red : c.Temp >= 70 ? Amber : Green;   // 176 F / 158 F
            BusyBar.Value = c.Util;
            BusyText.Text = $"{c.Util}%";
            double memPct = c.MemTotal > 0 ? 100.0 * c.MemUsed / c.MemTotal : 0;
            MemBar.Value = memPct;
            MemBar.Foreground = memPct >= 95 ? Red : memPct >= 85 ? Amber : Accent;
            MemPctText.Text = $"{memPct:N0}%";
            MemText.Text = $"{c.MemUsed / 1024.0:N1} of {c.MemTotal / 1024.0:N1} GB";
            var power = double.TryParse(c.Power, out var p) && double.TryParse(c.PowerLimit, out var pl)
                ? $"{p:N0} of {pl:N0} W" : "n/a";
            var fan = int.TryParse(c.Fan, out var f) ? $"   ·   Fan {f}%" : "";
            PowerText.Text = $"Power {power}{fan}";
        }
        else if (s.Error is null)
        {
            ErrorText.Text = "No NVIDIA card found by nvidia-smi (check GPUMONITOR_GPU if you set it).";
        }

        AppsList.ItemsSource = s.Apps.Take(10).Select(a => new
        {
            Name = a.Procs > 1 ? $"{a.App}  ×{a.Procs}" : a.App,
            Mem = a.MemMB >= 1024 ? $"{a.MemMB / 1024:N1} GB" : $"{a.MemMB:N0} MB",
            Busy = $"{a.Busy:N0}%",
            BusyBrush = a.Busy >= 50 ? Accent : a.Busy >= 1 ? Fg : Dim,
        }).ToList();

        RenderNow(s);

        RenderSessions(s.Sessions);

        // Queue: open requests from other programs (this app's own polling is excluded).
        int open = s.Callers.Count;
        int running = s.Jobs.Count;
        int waiting = Math.Max(0, open - running);
        OllamaReqText.Text = s.Models is null ? "not running" : open.ToString();
        OllamaReqText.Foreground = waiting > 0 ? Amber : Fg;
        OllamaNote.Text = s.Models is null ? ""
            : open == 0 && running == 0 ? "idle"
            : $"{running} running, {(waiting > 0 ? $"about {waiting}" : "none")} waiting"
              + (s.Callers.Distinct().Count() is var n && n > 0 ? $"  ·  from {string.Join(", ", s.Callers.Distinct().Take(3))}" : "");
        ModelsList.ItemsSource = (s.Models ?? new()).Select(m => new
        {
            Name = m.Name,
            Right = $"{m.VramGB:N1} GB" + (m.Expires is { } e && e > DateTime.Now
                ? $"  ·  unloads in {Math.Max(0, (int)(e - DateTime.Now).TotalMinutes)} min" : ""),
        }).ToList();

        ComfyText.Text = s.ComfyRunning is null ? "not running"
            : $"{s.ComfyRunning} running, {s.ComfyPending} waiting";
        ComfyText.Foreground = s.ComfyPending > 0 ? Amber : Fg;
    }
}

/// <summary>One row of the sessions grid (properties so WPF can bind and sort).</summary>
public record SessionView(string Display, string Name, bool Running, int Calls, long TokensIn, long TokensOut,
                          long Tokens, double Pct, string Last, string Tip);
