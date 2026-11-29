using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace FloodgatePrioritySpike;

internal enum Level { Critical = 0, High = 1, Normal = 2, Low = 3 }

internal sealed class Held
{
    public byte[] Data = Array.Empty<byte>();
    public int Len;
    public WinDivertNative.Address Addr;
    public long ReleaseAt;
}

internal sealed class App
{
    public App(string name, Level level, int limitKBps, double queueSeconds)
    {
        Name = name;
        Level = level;
        LimitKBps = limitKBps;
        Pacer = new Pacer(1024L * 1024, queueSeconds);
    }

    public string Name { get; }
    public Level Level { get; }
    public int LimitKBps { get; }
    public Pacer Pacer { get; }
    public ConcurrentQueue<Held> Queue { get; } = new();
    public volatile bool Paced;

    public long ArrivedBytes;
    public long ReleasedBytes;
    public long Drops;

    // Controller thread only.
    public long CtlPrevArrived;
    public long CtlPrevReleased;
    public double ArrivedKBps;
    public double ReleasedKBps;
    public double CapKBps = double.PositiveInfinity;

    // Stats thread only.
    public long StatPrevArrived;
    public long StatPrevReleased;
    public readonly List<double> ReleasedWhenBusy = new();
    public readonly List<double> ReleasedWhenCapped = new();
}

internal sealed record Options(List<(string Name, Level Level, int LimitKBps)> Apps, int LinkKBps, int FloorKBps, int Seconds, double QueueSeconds)
{
    private const string Usage =
        "Usage: FloodgatePrioritySpike --app <name>=<level>[:<limitKBps>] [--app ...] [--link-kbps <n>] [--floor-kbps <n>] [--seconds <n>] [--queue-seconds <x>]\n" +
        "  --app            process name (no .exe), priority level (critical|high|normal|low), optional limit in KB/s\n" +
        "                   example: --app msedge=high --app curl=low   or   --app curl=low:500\n" +
        "  --link-kbps      total download speed in KB/s; if omitted it is estimated from recent peak traffic\n" +
        "  --floor-kbps     smallest rate a squeezed app keeps (default 32)\n" +
        "  --seconds        stop by itself after n seconds (default: until Ctrl+C)\n" +
        "  --queue-seconds  longest a packet may be held before it is dropped (default 1.0)";

    public static Options? Parse(string[] args)
    {
        var apps = new List<(string, Level, int)>();
        int link = 0, floor = 32, seconds = 0;
        double queue = 1.0;

        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string? value = i + 1 < args.Length ? args[i + 1] : null;
            bool ok = value is not null;
            i++;
            if (ok)
            {
                switch (name)
                {
                    case "--app":
                        ok = TryParseApp(value!, out var app);
                        if (ok) { apps.Add(app); }
                        break;
                    case "--link-kbps":
                        ok = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out link) && link >= 1;
                        break;
                    case "--floor-kbps":
                        ok = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out floor) && floor >= 1;
                        break;
                    case "--seconds":
                        ok = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) && seconds >= 0;
                        break;
                    case "--queue-seconds":
                        ok = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out queue) && queue > 0;
                        break;
                    default:
                        ok = false;
                        break;
                }
            }
            if (!ok)
            {
                Console.WriteLine($"Problem with argument '{name}'.");
                Console.WriteLine(Usage);
                return null;
            }
        }
        if (apps.Count == 0)
        {
            Console.WriteLine("Give at least one --app.");
            Console.WriteLine(Usage);
            return null;
        }
        return new Options(apps, link, floor, seconds, queue);
    }

    private static bool TryParseApp(string text, out (string, Level, int) app)
    {
        app = default;
        int eq = text.IndexOf('=');
        if (eq <= 0) { return false; }
        string name = text[..eq];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { name = name[..^4]; }
        string rest = text[(eq + 1)..];
        int limit = 0;
        int colon = rest.IndexOf(':');
        if (colon >= 0)
        {
            if (!int.TryParse(rest[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1) { return false; }
            rest = rest[..colon];
        }
        if (!Enum.TryParse(rest, true, out Level level) || !Enum.IsDefined(level)) { return false; }
        app = (name, level, limit);
        return true;
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        Options? options = Options.Parse(args);
        return options is null ? 64 : new Spike(options).Run();
    }
}

/// <summary>
/// Throwaway spike for ticket #15. Inbound TCP only. The highest active priority level is never touched.
/// Lower levels are capped at (estimated total bandwidth minus what the higher levels actually use), never below a floor.
/// An optional per-app limit also applies and the lower rate wins. Flows that began before launch are not matched.
/// </summary>
internal sealed unsafe class Spike
{
    private const double ActiveKBps = 16.0;

    private readonly Options _o;
    private readonly List<App> _apps = new();
    private readonly ConcurrentDictionary<uint, uint> _flows = new();
    private volatile Dictionary<uint, App> _appByPid = new();
    private volatile bool _stop;
    private IntPtr _flowHandle = IntPtr.Zero;
    private IntPtr _netHandle = IntPtr.Zero;

    private long _recvBytes;
    private long _passBytes;
    private long _unmatched;
    private double _smoothTotalKBps;
    private double _estimateKBps;

    public Spike(Options options)
    {
        _o = options;
        foreach (var a in options.Apps)
        {
            _apps.Add(new App(a.Name, a.Level, a.LimitKBps, options.QueueSeconds));
        }
        _estimateKBps = options.LinkKBps;
    }

    public int Run()
    {
        bool admin = IsAdmin();
        Console.WriteLine("Floodgate priority spike (ticket #15)");
        Console.WriteLine($"OS: {RuntimeInformation.OSDescription} | admin: {admin}");
        foreach (App a in _apps)
        {
            Console.WriteLine($"App: {a.Name} | level {a.Level} | limit {(a.LimitKBps > 0 ? a.LimitKBps + " KB/s" : "none")}");
        }
        Console.WriteLine($"Total bandwidth: {(_o.LinkKBps > 0 ? _o.LinkKBps + " KB/s (given)" : "estimated from recent peak")} | floor {_o.FloorKBps} KB/s");

        if (!admin)
        {
            Console.WriteLine("RESULT: not started. Run this PowerShell window as Administrator.");
            return 3;
        }
        string dir = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(dir, "WinDivert.dll")) || !File.Exists(Path.Combine(dir, "WinDivert64.sys")))
        {
            Console.WriteLine("RESULT: not started. WinDivert.dll / WinDivert64.sys missing next to the program. Run setup.ps1 first.");
            return 4;
        }

        WinDivertNative.timeBeginPeriod(1);
        try { return RunCore(); }
        finally { WinDivertNative.timeEndPeriod(1); }
    }

    private int RunCore()
    {
        _flowHandle = WinDivertNative.Open("tcp", WinDivertNative.LayerFlow, 0, WinDivertNative.FlagSniff | WinDivertNative.FlagRecvOnly);
        if (_flowHandle == WinDivertNative.InvalidHandle)
        {
            Console.WriteLine($"RESULT: flow-layer open FAILED. {WinDivertNative.Describe(Marshal.GetLastWin32Error())}");
            return 10;
        }
        _netHandle = WinDivertNative.Open("inbound and tcp and !loopback", WinDivertNative.LayerNetwork, 0, 0);
        if (_netHandle == WinDivertNative.InvalidHandle)
        {
            Console.WriteLine($"RESULT: network-layer open FAILED. {WinDivertNative.Describe(Marshal.GetLastWin32Error())}");
            WinDivertNative.Close(_flowHandle);
            return 11;
        }

        Console.WriteLine("RESULT: driver loaded and both handles opened.");
        Console.WriteLine("Start the downloads AFTER this point (connections already open are not matched). Ctrl+C stops.");
        Console.WriteLine();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop(); };

        var threads = new List<Thread>
        {
            new(FlowLoop) { IsBackground = true, Name = "flow" },
            new(PidRefreshLoop) { IsBackground = true, Name = "pids" },
            new(CaptureLoop) { IsBackground = true, Name = "capture" },
            new(SendLoop) { IsBackground = true, Name = "send" },
            new(ControllerLoop) { IsBackground = true, Name = "controller" },
            new(StatsLoop) { IsBackground = true, Name = "stats" },
        };
        foreach (Thread t in threads) { t.Start(); }

        var clock = Stopwatch.StartNew();
        while (!_stop)
        {
            Thread.Sleep(100);
            if (_o.Seconds > 0 && clock.Elapsed.TotalSeconds >= _o.Seconds) { Stop(); }
        }
        foreach (Thread t in threads) { t.Join(2000); }
        WinDivertNative.Close(_netHandle);
        WinDivertNative.Close(_flowHandle);
        PrintSummary();
        return 0;
    }

    private void Stop()
    {
        if (_stop) { return; }
        _stop = true;
        if (_flowHandle != IntPtr.Zero) { WinDivertNative.Shutdown(_flowHandle, WinDivertNative.ShutdownBoth); }
        if (_netHandle != IntPtr.Zero) { WinDivertNative.Shutdown(_netHandle, WinDivertNative.ShutdownBoth); }
    }

    private void FlowLoop()
    {
        int errors = 0;
        while (!_stop)
        {
            WinDivertNative.Address addr;
            if (!WinDivertNative.Recv(_flowHandle, null, 0, null, &addr))
            {
                if (_stop) { break; }
                if (++errors > 200)
                {
                    Console.WriteLine($"flow: giving up. {WinDivertNative.Describe(Marshal.GetLastWin32Error())}");
                    Stop();
                    break;
                }
                Thread.Sleep(5);
                continue;
            }
            if (addr.Layer != WinDivertNative.LayerFlow) { continue; }
            uint key = Key(addr.LocalPort, addr.RemotePort);
            if (addr.Event == WinDivertNative.EventFlowEstablished) { _flows[key] = addr.ProcessId; }
            else if (addr.Event == WinDivertNative.EventFlowDeleted) { _flows.TryRemove(key, out _); }
        }
    }

    private void PidRefreshLoop()
    {
        var lastCounts = new Dictionary<string, int>();
        while (!_stop)
        {
            var map = new Dictionary<uint, App>();
            foreach (App app in _apps)
            {
                int count = 0;
                foreach (Process p in Process.GetProcessesByName(app.Name))
                {
                    map[(uint)p.Id] = app;
                    count++;
                    p.Dispose();
                }
                if (!lastCounts.TryGetValue(app.Name, out int prev) || prev != count)
                {
                    lastCounts[app.Name] = count;
                    Console.WriteLine(count == 0
                        ? $"[info] No running process named '{app.Name}' (Task Manager > Details, without .exe)."
                        : $"[info] {count} running '{app.Name}' process(es).");
                }
            }
            _appByPid = map;
            for (int i = 0; i < 10 && !_stop; i++) { Thread.Sleep(100); }
        }
    }

    private void CaptureLoop()
    {
        byte[] buffer = new byte[65535];
        int errors = 0;
        fixed (byte* p = buffer)
        {
            while (!_stop)
            {
                WinDivertNative.Address addr;
                uint len;
                if (!WinDivertNative.Recv(_netHandle, p, (uint)buffer.Length, &len, &addr))
                {
                    if (_stop) { break; }
                    if (++errors > 200)
                    {
                        Console.WriteLine($"capture: giving up. {WinDivertNative.Describe(Marshal.GetLastWin32Error())}");
                        Stop();
                        break;
                    }
                    Thread.Sleep(5);
                    continue;
                }
                Interlocked.Add(ref _recvBytes, len);

                App? app = null;
                if (TryGetTcpPorts(p, len, out ushort srcPort, out ushort dstPort))
                {
                    if (_flows.TryGetValue(Key(dstPort, srcPort), out uint pid))
                    {
                        _appByPid.TryGetValue(pid, out app);
                    }
                    else
                    {
                        Interlocked.Increment(ref _unmatched);
                    }
                }

                uint sent;
                if (app is null)
                {
                    WinDivertNative.Send(_netHandle, p, len, &sent, &addr);
                    Interlocked.Add(ref _passBytes, len);
                    continue;
                }

                Interlocked.Add(ref app.ArrivedBytes, len);
                if (!app.Paced)
                {
                    WinDivertNative.Send(_netHandle, p, len, &sent, &addr);
                    Interlocked.Add(ref app.ReleasedBytes, len);
                }
                else if (app.Pacer.TryReserve((int)len, out long releaseAt))
                {
                    var held = new Held { Data = new byte[len], Len = (int)len, Addr = addr, ReleaseAt = releaseAt };
                    Buffer.BlockCopy(buffer, 0, held.Data, 0, (int)len);
                    app.Queue.Enqueue(held);
                }
                else
                {
                    Interlocked.Increment(ref app.Drops);
                }
            }
        }
    }

    private void SendLoop()
    {
        while (!_stop)
        {
            bool any = false;
            long soonest = long.MaxValue;
            long now = Stopwatch.GetTimestamp();
            foreach (App app in _apps)
            {
                while (app.Queue.TryPeek(out Held? head))
                {
                    if (head.ReleaseAt > now)
                    {
                        soonest = Math.Min(soonest, head.ReleaseAt);
                        break;
                    }
                    if (!app.Queue.TryDequeue(out Held? item)) { break; }
                    WinDivertNative.Address addr = item.Addr;
                    uint sent;
                    fixed (byte* d = item.Data)
                    {
                        WinDivertNative.Send(_netHandle, d, (uint)item.Len, &sent, &addr);
                    }
                    Interlocked.Add(ref app.ReleasedBytes, item.Len);
                    any = true;
                }
            }
            if (!any)
            {
                bool dueSoon = soonest != long.MaxValue &&
                               (soonest - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency < 1.0;
                if (dueSoon) { Thread.Yield(); } else { Thread.Sleep(1); }
            }
        }
    }

    // Every 250 ms: measure, estimate total bandwidth, and set each app's cap from the levels above it.
    private void ControllerLoop()
    {
        const double alpha = 0.5;
        var clock = Stopwatch.StartNew();
        double last = 0;
        long prevRecv = 0;
        while (!_stop)
        {
            Thread.Sleep(250);
            double now = clock.Elapsed.TotalSeconds;
            double dt = now - last;
            last = now;
            if (dt <= 0) { continue; }

            long recv = Interlocked.Read(ref _recvBytes);
            double cur = (recv - prevRecv) / 1024.0 / dt;
            prevRecv = recv;
            _smoothTotalKBps = alpha * cur + (1 - alpha) * _smoothTotalKBps;
            _estimateKBps = _o.LinkKBps > 0
                ? _o.LinkKBps
                : Math.Max(_smoothTotalKBps, _estimateKBps * Math.Pow(0.98, dt));

            foreach (App app in _apps)
            {
                long a = Interlocked.Read(ref app.ArrivedBytes);
                long r = Interlocked.Read(ref app.ReleasedBytes);
                double aRate = (a - app.CtlPrevArrived) / 1024.0 / dt;
                double rRate = (r - app.CtlPrevReleased) / 1024.0 / dt;
                app.CtlPrevArrived = a;
                app.CtlPrevReleased = r;
                app.ArrivedKBps = alpha * aRate + (1 - alpha) * app.ArrivedKBps;
                app.ReleasedKBps = alpha * rRate + (1 - alpha) * app.ReleasedKBps;
            }

            foreach (App app in _apps)
            {
                bool higherActive = false;
                double higherUse = 0;
                foreach (App other in _apps)
                {
                    if (other.Level < app.Level && other.ArrivedKBps > ActiveKBps)
                    {
                        higherActive = true;
                        higherUse += other.ReleasedKBps;
                    }
                }
                double cap = double.PositiveInfinity;
                if (higherActive)
                {
                    cap = Math.Max(_o.FloorKBps, _estimateKBps - higherUse);
                }
                if (app.LimitKBps > 0)
                {
                    cap = Math.Min(cap, app.LimitKBps);
                }
                app.CapKBps = cap;
                if (double.IsPositiveInfinity(cap))
                {
                    app.Paced = false;
                }
                else
                {
                    app.Pacer.SetRate((long)(cap * 1024));
                    app.Paced = true;
                }
            }
        }
    }

    private void StatsLoop()
    {
        using Process self = Process.GetCurrentProcess();
        string csvPath = Path.Combine(AppContext.BaseDirectory, $"priority-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var header = new System.Text.StringBuilder("second,estimate_KBps");
        foreach (App a in _apps) { header.Append($",{a.Name}_arrived,{a.Name}_released,{a.Name}_cap"); }
        header.Append(",cpu_percent_one_core\n");
        File.WriteAllText(csvPath, header.ToString());

        Console.WriteLine("Each app shows: arrived / released / cap in KB/s (cap '-' = not held back). Seconds with no traffic are still printed.");
        TimeSpan prevCpu = self.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        double lastTick = 0;
        int second = 0;
        var cpuSamples = new List<double>();

        while (!_stop)
        {
            Thread.Sleep(1000);
            if (_stop) { break; }
            double now = clock.Elapsed.TotalSeconds;
            double dt = now - lastTick;
            lastTick = now;
            second++;

            self.Refresh();
            TimeSpan cpuNow = self.TotalProcessorTime;
            double cpu = (cpuNow - prevCpu).TotalSeconds / dt * 100.0;
            prevCpu = cpuNow;
            cpuSamples.Add(cpu);

            var line = new System.Text.StringBuilder(FormattableString.Invariant($"{second,3} | est {_estimateKBps,7:0} |"));
            var csv = new System.Text.StringBuilder(FormattableString.Invariant($"{second},{_estimateKBps:0}"));
            foreach (App a in _apps)
            {
                long arr = Interlocked.Read(ref a.ArrivedBytes);
                long rel = Interlocked.Read(ref a.ReleasedBytes);
                double arrKb = (arr - a.StatPrevArrived) / 1024.0 / dt;
                double relKb = (rel - a.StatPrevReleased) / 1024.0 / dt;
                a.StatPrevArrived = arr;
                a.StatPrevReleased = rel;
                double cap = a.CapKBps;
                bool capped = !double.IsPositiveInfinity(cap);
                if (arrKb > ActiveKBps)
                {
                    a.ReleasedWhenBusy.Add(relKb);
                    if (capped) { a.ReleasedWhenCapped.Add(relKb); }
                }
                string capText = capped ? cap.ToString("0", CultureInfo.InvariantCulture) : "-";
                line.Append(FormattableString.Invariant($" {a.Name}({a.Level}) {arrKb,6:0}/{relKb,6:0}/{capText,5} |"));
                csv.Append(FormattableString.Invariant($",{arrKb:0.0},{relKb:0.0},{(capped ? cap.ToString("0.0", CultureInfo.InvariantCulture) : "")}"));
            }
            line.Append(FormattableString.Invariant($" cpu {cpu,4:0.0}%"));
            csv.Append(FormattableString.Invariant($",{cpu:0.0}\n"));
            Console.WriteLine(line.ToString());
            File.AppendAllText(csvPath, csv.ToString());
        }
        double avgCpu = cpuSamples.Count > 0 ? cpuSamples.Average() : 0;
        Console.WriteLine(FormattableString.Invariant($"[info] Per-second data saved to {csvPath}. Average CPU {avgCpu:0.0}% of one core."));
    }

    private void PrintSummary()
    {
        Console.WriteLine();
        Console.WriteLine("=== SUMMARY ===");
        Console.WriteLine(FormattableString.Invariant($"Final bandwidth estimate: {_estimateKBps:0} KB/s | unmatched packets: {Interlocked.Read(ref _unmatched)}"));
        foreach (App a in _apps)
        {
            string busy = a.ReleasedWhenBusy.Count > 0 ? a.ReleasedWhenBusy.Average().ToString("0", CultureInfo.InvariantCulture) : "n/a";
            string capped = a.ReleasedWhenCapped.Count > 0 ? a.ReleasedWhenCapped.Average().ToString("0", CultureInfo.InvariantCulture) : "n/a";
            Console.WriteLine(FormattableString.Invariant(
                $"RESULT: {a.Name} ({a.Level}): average {busy} KB/s while busy, {capped} KB/s while held back ({a.ReleasedWhenCapped.Count} s), drops {Interlocked.Read(ref a.Drops)}"));
        }
    }

    private static uint Key(ushort localPort, ushort remotePort) => ((uint)localPort << 16) | remotePort;

    private static bool IsAdmin()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool TryGetTcpPorts(byte* p, uint len, out ushort srcPort, out ushort dstPort)
    {
        srcPort = 0;
        dstPort = 0;
        if (len < 20) { return false; }
        int version = p[0] >> 4;
        int offset;
        if (version == 4)
        {
            if (p[9] != 6) { return false; }
            offset = (p[0] & 0x0F) * 4;
        }
        else if (version == 6)
        {
            if (len < 40 || p[6] != 6) { return false; }
            offset = 40;
        }
        else
        {
            return false;
        }
        if (len < offset + 4) { return false; }
        srcPort = (ushort)((p[offset] << 8) | p[offset + 1]);
        dstPort = (ushort)((p[offset + 2] << 8) | p[offset + 3]);
        return true;
    }
}
