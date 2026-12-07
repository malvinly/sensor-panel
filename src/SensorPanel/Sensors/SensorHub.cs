using LibreHardwareMonitor.Hardware;

namespace SensorPanel.Sensors;

/// <summary>
/// Polls hardware into a flat snapshot of dotted keys ("cpu.load" -> 41.5).
/// Widgets bind to these keys by name. A key that could not be read is simply absent.
///
/// To add a key: either add a line to <see cref="Maps"/> (a LibreHardwareMonitor sensor,
/// find its name with `SensorPanel sensors`), or compute it in <see cref="AddDerived"/>, add it
/// to <see cref="ComputedKeys"/>, and list what it is computed from in <see cref="DerivedFrom"/>.
///
/// An NVIDIA GPU is read through <see cref="Nvml"/> instead. LHM then does not open the GPU
/// at all, so the GPU lines of Maps find nothing. "lhmGpu" in settings.json turns that off.
///
/// "fps" comes from <see cref="FrameCounter"/>, a source that costs something only while it runs,
/// so <see cref="Configure"/> starts it only while a widget shows the key and stops it otherwise.
/// A key like that is a third way to add one: a field, a few lines in Configure and Update, a line in Dump, and one in ComputedKeys.
/// disk.read and disk.write (<see cref="DiskActivity"/>), net.up and net.down (<see cref="NetworkActivity"/>) and the
/// weather.* keys (<see cref="Weather"/>) are added that way too.
/// </summary>
public sealed class SensorHub : IDisposable
{
    public Dictionary<string, double> Snapshot { get; } = [];

    /// <param name="Key">Snapshot key.</param>
    /// <param name="Hardware">LHM hardware kind(s) to look in.</param>
    /// <param name="Name">Exact LHM sensor name.</param>
    /// <param name="Scale">Multiplier applied to the raw value.</param>
    /// <param name="Device">Optional exact hardware name, e.g. a network adapter.</param>
    private sealed record Map(string Key, HardwareType[] Hardware, SensorType Type, string Name, double Scale = 1, string? Device = null);

    private static readonly HardwareType[] Cpu = [HardwareType.Cpu];
    private static readonly HardwareType[] Gpu = [HardwareType.GpuNvidia, HardwareType.GpuAmd, HardwareType.GpuIntel];
    private static readonly HardwareType[] Mem = [HardwareType.Memory];
    private static readonly HardwareType[] Board = [HardwareType.SuperIO];
    internal const double BytesToMB = 1.0 / (1024 * 1024);

    // When a key is listed more than once, the first sensor that exists wins.
    // Keys that share a first segment ("gpu.*") should all come from one device: sensorIntervals is
    // set per segment, and a device is polled as a whole.
    private static readonly Map[] Maps =
    [
        new("cpu.load",      Cpu, SensorType.Load,        "CPU Total"),
        new("cpu.temp",      Cpu, SensorType.Temperature, "Core (Tctl/Tdie)"),   // AMD
        new("cpu.temp",      Cpu, SensorType.Temperature, "CPU Package"),        // Intel
        new("cpu.freq",      Cpu, SensorType.Clock,       "Cores (Average)", 1 / 1000.0), // GHz
        new("cpu.power",     Cpu, SensorType.Power,       "Package"),            // AMD
        new("cpu.power",     Cpu, SensorType.Power,       "CPU Package"),        // Intel

        new("gpu.load",      Gpu, SensorType.Load,        "GPU Core"),
        new("gpu.temp",      Gpu, SensorType.Temperature, "GPU Core"),
        new("gpu.power",     Gpu, SensorType.Power,       "GPU Package"),
        new("gpu.fan",       Gpu, SensorType.Fan,         "GPU Fan 1"),                 // RPM
        new("gpu.mem.used",  Gpu, SensorType.SmallData,   "GPU Memory Used",  1 / 1024.0), // GB
        new("gpu.mem.total", Gpu, SensorType.SmallData,   "GPU Memory Total", 1 / 1024.0), // GB

        new("mem.used",      Mem, SensorType.Data,        "Memory Used",      Device: "Total Memory"), // GB
        new("mem.free",      Mem, SensorType.Data,        "Memory Available", Device: "Total Memory"), // GB
        new("mem.load",      Mem, SensorType.Load,        "Memory",           Device: "Total Memory"), // %

        // Motherboard fan headers (RPM). Names are board-specific; these are a Gigabyte X870's.
        new("fan.cpu",       Board, SensorType.Fan,       "CPU Fan"),
        new("fan.sys1",      Board, SensorType.Fan,       "System Fan #1"),
        new("fan.sys2",      Board, SensorType.Fan,       "System Fan #2"),
    ];

    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,    // the fan.* keys; board temperatures, for keys you add yourself
    };

    private readonly List<(string Key, ISensor Sensor, double Scale)> _found = [];  // each key's sensor, looked up once
    // "Every" is how many ticks pass between polls of a device: 1 = every tick.
    private List<(string Key, ISensor Sensor, double Scale, int Every)> _bound = [];
    private List<(IHardware Hardware, int Every)> _polled = [];     // only hardware that a key actually reads
    private readonly Nvml? _nvml;               // null: the GPU comes from LHM
    private List<string> _nvmlKeys = [];        // the gpu.* keys in use
    private int _nvmlEvery = 1;
    private long _tick;
    private bool _disk;                         // a disk space key (disk.total, .free, .used, .load) is in use
    private long _diskDue;                      // Environment.TickCount64 at which disk space is read again; 0 = next tick
    // Running only while a widget shows "fps". Null also when it would not start: each config switch tries again.
    private FrameCounter? _frames;
    // Open only while a widget shows one of their keys; null also when they could not be opened.
    private DiskActivity? _diskActivity;
    private Weather? _weather;
    // Null while no widget shows net.up or net.down. Not LHM's network support: see NetworkActivity.
    private NetworkActivity? _network;
    private int _netEvery = 1;
    private readonly WeatherSettings? _weatherSettings;
    private readonly WallPowerSettings _wallPower;

    private static readonly string[] DiskSpaceKeys = ["disk.total", "disk.free", "disk.used", "disk.load"];

    /// <summary>The first segment of each hardware key ("cpu", "gpu", ...): what sensorIntervals can name.</summary>
    /// "net" is read by <see cref="NetworkActivity"/> rather than LHM, but is polled per tick like a device.
    public static IEnumerable<string> Groups => Maps.Select(m => Group(m.Key)).Append("net").Distinct();

    private static string Group(string key) => key.Split('.')[0];

    /// <summary>Every key read from a hardware sensor; the `sensors` command binds them all.</summary>
    public static IEnumerable<string> HardwareKeys => Maps.Select(m => m.Key);

    /// <param name="refreshMs">Length of one tick. The caller runs <see cref="Update"/> once per tick.</param>
    /// <param name="intervals">Slower poll intervals in ms by key group, e.g. "gpu" -> 3000.</param>
    /// <param name="keys">The keys the widgets read; only these are bound, and only their devices polled.</param>
    /// <param name="lhmGpu">Read the GPU through LHM even when NVML is there ("lhmGpu" in settings.json).</param>
    /// <param name="weather">Where the weather.* keys are for ("weather" in settings.json).</param>
    /// <param name="wallPower">How power.wall is worked out from power.total ("wallPower" in settings.json).</param>
    public SensorHub(int refreshMs, IReadOnlyDictionary<string, int> intervals, IEnumerable<string> keys, bool lhmGpu,
        WeatherSettings? weather = null, WallPowerSettings? wallPower = null)
    {
        _weatherSettings = weather;
        _wallPower = wallPower ?? new();
        _nvml = lhmGpu ? null : Nvml.Open();
        _computer.IsGpuEnabled = _nvml is null;     // once LHM polls the GPU at all, it pays the whole 77 ms
        _computer.Open();
        var all = AllHardware().ToList();

        // LHM keeps a 24-hour history of every sensor's values, which nothing here reads. Turn it
        // off, also for the sensors that a device only lists once it has been polled (below).
        foreach (var hardware in all)
        {
            foreach (var sensor in hardware.Sensors) sensor.ValuesTimeWindow = TimeSpan.Zero;
            hardware.SensorAdded += sensor => sensor.ValuesTimeWindow = TimeSpan.Zero;
        }

        // Some devices (the motherboard's SuperIO chips) only list a sensor once it has
        // produced a value, so poll everything once before looking sensors up by name.
        foreach (var hardware in all) hardware.Update();

        foreach (var map in Maps)
        {
            if (_found.Any(f => f.Key == map.Key)) continue;
            var sensor = all
                .Where(h => map.Hardware.Contains(h.HardwareType) && (map.Device is null || h.Name == map.Device))
                .SelectMany(h => h.Sensors)
                .FirstOrDefault(s => s.SensorType == map.Type && s.Name == map.Name);
            if (sensor is not null) _found.Add((map.Key, sensor, map.Scale));
        }

        try { Configure(refreshMs, intervals, keys); }
        catch { Dispose(); throw; }
    }

    /// <summary>
    /// Sets the tick length, poll intervals and keys in use; the tray app calls this when it switches config.
    /// The hardware stays open: a second SensorHub cannot stand in, because closing one breaks
    /// the other (LibreHardwareMonitor shares state between them).
    /// If this throws, nothing has changed.
    /// </summary>
    public void Configure(int refreshMs, IReadOnlyDictionary<string, int> intervals, IEnumerable<string> keys)
    {
        var used = KeysToRead(keys);
        int Every(string group) => TicksPerPoll(refreshMs, intervals, group);
        var bound = _found.Where(f => used.Contains(f.Key)).Select(f => (f.Key, f.Sensor, f.Scale, Every: Every(Group(f.Key)))).ToList();

        List<string> nvmlKeys = _nvml is null ? [] : Nvml.Keys.Where(used.Contains).ToList();
        int nvmlEvery = Every("gpu");
        if (nvmlKeys.Count > 0 && nvmlEvery > 1) Log.Info($"Polling the GPU (NVML) every {nvmlEvery * refreshMs} ms.");

        var polled = new List<(IHardware Hardware, int Every)>();
        foreach (var device in bound.GroupBy(b => b.Sensor.Hardware))
        {
            // Only possible when two key groups read from the same device (see the note on Maps).
            if (device.Select(b => b.Every).Distinct().Count() > 1)
                throw new InvalidDataException(
                    $"sensorIntervals: these keys are all read from one device ({device.Key.Name}), which is polled as a whole, " +
                    "so their groups must share one interval: " +
                    string.Join(", ", device.Select(b => $"{b.Key} = {b.Every * refreshMs} ms")) + ".");

            int every = device.First().Every;
            polled.Add((device.Key, every));
            if (every > 1) Log.Info($"Polling {device.Key.Name} every {every * refreshMs} ms.");
        }

        Snapshot.Clear();   // a key the new config no longer reads would otherwise keep its last value
        (_bound, _polled, _nvmlKeys, _nvmlEvery, _tick) = (bound, polled, nvmlKeys, nvmlEvery, 0);     // tick 0 polls every device
        (_disk, _diskDue) = (used.Overlaps(DiskSpaceKeys), 0);     // and the disk, since its keys were just cleared

        if (_frames is { Ended: true } || !used.Contains("fps")) { _frames?.Dispose(); _frames = null; }
        if (used.Contains("fps")) _frames ??= FrameCounter.Start();

        // Kept across a switch to another layout that shows their keys, like the frame counter: the
        // weather's reading and schedule carry over, and each writes its keys back on the next tick.
        if (used.Contains(DiskActivity.ReadKey) || used.Contains(DiskActivity.WriteKey)) _diskActivity ??= DiskActivity.Open();
        else { _diskActivity?.Dispose(); _diskActivity = null; }
        _netEvery = Every("net");
        if (used.Contains(NetworkActivity.UpKey) || used.Contains(NetworkActivity.DownKey)) _network ??= new();
        else _network = null;
        if (used.Overlaps(Weather.Keys)) _weather ??= Weather.Open(_weatherSettings);
        else { _weather?.Dispose(); _weather = null; }
    }

    /// <summary>The keys widgets show, plus the keys a computed one among them is computed from.</summary>
    internal static HashSet<string> KeysToRead(IEnumerable<string> keys) =>
        keys.SelectMany(k => DerivedFrom.GetValueOrDefault(k, []).Prepend(k)).ToHashSet();

    /// <summary>
    /// How many ticks pass between polls of a key group's device: 1 = every tick. A group's
    /// interval can only slow its device down, and is rounded up to whole ticks.
    /// </summary>
    internal static int TicksPerPoll(int refreshMs, IReadOnlyDictionary<string, int> intervals, string group)
    {
        int ms = Math.Max(refreshMs, intervals.GetValueOrDefault(group, refreshMs));
        return (ms + refreshMs - 1) / refreshMs;
    }

    public void Update()
    {
        foreach (var (hardware, every) in _polled)
            if (_tick % every == 0) hardware.Update();

        foreach (var (key, sensor, scale, every) in _bound)
        {
            if (_tick % every != 0) continue;   // device not polled this tick: the key keeps its last value

            // Without elevation LHM reports 0 for these instead of nothing; 0 is never a real reading.
            bool bogus = sensor.Value == 0 && sensor.SensorType is SensorType.Temperature or SensorType.Power or SensorType.Clock;
            if (sensor.Value is float v && !bogus) Snapshot[key] = v * scale;
            else Snapshot.Remove(key);
        }
        if (_tick % _nvmlEvery == 0) _nvml?.Read(_nvmlKeys, Snapshot);
        if (_frames?.Read() is double fps) Snapshot["fps"] = fps;
        else Snapshot.Remove("fps");
        _diskActivity?.Read(Snapshot);
        if (_tick % _netEvery == 0) _network?.Read(Snapshot);
        _weather?.Read(Snapshot);
        _tick++;
        AddDerived();
    }

    /// <summary>
    /// The read keys that a key in <see cref="AddDerived"/> is computed from. They are polled
    /// whenever that key is in use, even if no widget shows them; list them here, or it reads "--".
    /// </summary>
    private static readonly Dictionary<string, string[]> DerivedFrom = new()
    {
        ["mem.total"] = ["mem.used", "mem.free"],
        ["power.total"] = ["cpu.power", "gpu.power"],
        ["power.wall"] = ["cpu.power", "gpu.power"],    // through power.total, which AddDerived works out first
    };

    /// <summary>
    /// Every key written by <see cref="AddDerived"/> and <see cref="Update"/> rather than read from
    /// a sensor in <see cref="Maps"/>. Keep it in step with them: the tests check each shipped
    /// layout's keys against this and <see cref="HardwareKeys"/>.
    /// </summary>
    internal static readonly string[] ComputedKeys =
    [
        "mem.total",
        "power.total",
        "power.wall",
        .. DiskSpaceKeys,
        DiskActivity.ReadKey, DiskActivity.WriteKey,
        NetworkActivity.UpKey, NetworkActivity.DownKey,
        "uptime.days", "uptime.hours", "uptime.minutes",
        "fps",
        .. Weather.Keys,
    ];

    /// <summary>
    /// Values that are computed rather than read. This is the extension point: there is no
    /// expression language in the config, so anything derived gets a few lines here and a key.
    /// </summary>
    private void AddDerived()
    {
        if (Snapshot.TryGetValue("mem.used", out var used) && Snapshot.TryGetValue("mem.free", out var free))
            Snapshot["mem.total"] = used + free;

        // The CPU package and the graphics card: most of what the PC draws, but not all of it, and
        // not what the wall socket sees. Like any key, it is absent ("--") when either is missing,
        // rather than a total that quietly leaves one out.
        if (Snapshot.TryGetValue("cpu.power", out var cpuPower) && Snapshot.TryGetValue("gpu.power", out var gpuPower))
        {
            Snapshot["power.total"] = cpuPower + gpuPower;
            Snapshot["power.wall"] = _wallPower.At(cpuPower + gpuPower);
        }
        else { Snapshot.Remove("power.total"); Snapshot.Remove("power.wall"); }

        // Each read of drive space is a GetDiskFreeSpaceEx call, for numbers that move over
        // minutes; between reads the keys keep their values in the snapshot.
        if (_disk && Environment.TickCount64 >= _diskDue)
        {
            const double GB = 1024.0 * 1024 * 1024;
            var c = new DriveInfo("C");
            long size = c.TotalSize, available = c.AvailableFreeSpace;
            Snapshot["disk.total"] = size / GB;
            Snapshot["disk.free"] = available / GB;
            Snapshot["disk.used"] = (size - available) / GB;
            Snapshot["disk.load"] = 100.0 * (size - available) / size;
            _diskDue = Environment.TickCount64 + 30_000;
        }

        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        Snapshot["uptime.days"] = uptime.Days;
        Snapshot["uptime.hours"] = uptime.Hours;
        Snapshot["uptime.minutes"] = uptime.Minutes;
    }

    private IEnumerable<IHardware> AllHardware()
    {
        foreach (var hardware in _computer.Hardware)
        {
            yield return hardware;
            foreach (var sub in hardware.SubHardware) yield return sub;
        }
    }

    /// <summary>`SensorPanel sensors`: everything LHM can see, then the keys widgets can bind to.</summary>
    public void Dump(TextWriter output)
    {
        // The listing is where names for Maps are found, so it shows the GPU's LHM sensors even
        // while NVML feeds the keys. Opened after the keys were bound, it adds nothing to them.
        _computer.IsGpuEnabled = true;
        foreach (var hardware in AllHardware())
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            hardware.Update();
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            output.WriteLine($"{hardware.HardwareType}: {hardware.Name}   (poll {ms:F1} ms{(_polled.Any(p => p.Hardware == hardware) ? ", in use" : "")})");
            foreach (var s in hardware.Sensors.OrderBy(s => s.SensorType).ThenBy(s => s.Index))
                output.WriteLine($"    {s.SensorType,-12} {s.Name,-32} {s.Value}");
        }

        _disk = true;   // the listing binds HardwareKeys, which has no disk.* key; list it like the other computed keys
        _diskActivity ??= DiskActivity.Open();
        _network ??= new();
        _diskActivity?.Read(Snapshot);      // the rates need two reads, a moment apart
        _network.Read(Snapshot);
        Thread.Sleep(250);
        Update();
        output.WriteLine($"\nKeys available to widgets (gpu.* from {(_nvml is null ? "LibreHardwareMonitor" : "NVML")}):");
        foreach (var (key, value) in Snapshot.OrderBy(p => p.Key))
            output.WriteLine($"    {key,-16} {value:0.###}");
        // Not started here: it counts the foreground window, which is this terminal, and needs a second tick.
        output.WriteLine($"    {"fps",-16} (frames per second of the foreground app, counted while a widget shows it)");
        output.WriteLine($"    {"weather.*",-16} ({string.Join(", ", Weather.Keys)}: from Open-Meteo, fetched while a widget shows one; see settings.json)");
    }

    public void Dispose()
    {
        _computer.Close();
        _nvml?.Dispose();
        _frames?.Dispose();
        _diskActivity?.Dispose();
        _weather?.Dispose();
    }
}

/// <summary>
/// settings.json's "wallPower": what the PC draws from the wall, as a straight line through
/// power.total (CPU + GPU), which leaves out the board, RAM, fans, drives and the PSU's own losses.
/// The defaults are an estimate for a Ryzen 7 9850X3D, RTX 5070 Ti, X870 board, 7 ARGB fans, 2 NVMe
/// drives and a 1000 W Gold PSU. Measured at the wall, two readings give the line: see docs/guide.md.
/// </summary>
public sealed class WallPowerSettings
{
    /// <summary>Watts at the wall for each watt of power.total.</summary>
    public double Scale { get; set; } = 1.15;
    /// <summary>Watts at the wall on top of that.</summary>
    public double Offset { get; set; } = 49;

    public double At(double total) => Scale * total + Offset;
}

