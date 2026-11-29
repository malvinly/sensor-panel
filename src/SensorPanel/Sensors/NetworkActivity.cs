using System.Diagnostics;
using System.Net.NetworkInformation;

namespace SensorPanel.Sensors;

/// <summary>
/// net.up and net.down: the "Ethernet" adapter's upload and download rates in MB/s, from the byte
/// counters Windows keeps for it. LibreHardwareMonitor's network support gave the same numbers, but
/// it rereads the adapters on a thread of its own whenever an address changes, and when an adapter
/// vanishes mid-read (as around sleep and wake) it throws there, where nothing can catch it, and
/// the app dies. Here every read is on the caller's thread and a failure only means "--".
/// </summary>
internal sealed class NetworkActivity
{
    public const string UpKey = "net.up", DownKey = "net.down";
    public const string Adapter = "Ethernet";

    /// <summary>Longer than any refresh: a gap like this is the panel having been paused (see DiskActivity).</summary>
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    /// <summary>How long to wait before looking for the adapter again after it was missing.</summary>
    private const long RetryMs = 5_000;

    private NetworkInterface? _adapter;         // null: not found yet, or lost; looked up again after RetryMs
    private long _retryAt;                      // Environment.TickCount64 at which to look again
    private (long Sent, long Received, long At)? _last;
    private bool _failing;                      // logged once per run of failures

    /// <summary>
    /// Writes both keys from the bytes moved since the last call. The first call, and the first after
    /// a pause or after the adapter came back, only take the counters, and the keys stay absent.
    /// </summary>
    public void Read(Dictionary<string, double> snapshot)
    {
        long now = Stopwatch.GetTimestamp();
        if (Counters() is not var (sent, received))
        {
            _last = null;
            snapshot.Remove(UpKey);
            snapshot.Remove(DownKey);
            return;
        }

        if (_last is var (lastSent, lastReceived, at) && now > at && Stopwatch.GetElapsedTime(at, now) < MaxGap)
        {
            double seconds = Stopwatch.GetElapsedTime(at, now).TotalSeconds;
            // A drop would mean the counters were reset; a negative rate is no reading.
            snapshot[UpKey] = Math.Max(0, sent - lastSent) * SensorHub.BytesToMB / seconds;
            snapshot[DownKey] = Math.Max(0, received - lastReceived) * SensorHub.BytesToMB / seconds;
        }
        else
        {
            snapshot.Remove(UpKey);
            snapshot.Remove(DownKey);
        }
        _last = (sent, received, now);
    }

    /// <summary>The adapter's byte totals, or null (logged once) when it is missing or will not give them.</summary>
    private (long Sent, long Received)? Counters()
    {
        try
        {
            if (_adapter is null)
            {
                if (Environment.TickCount64 < _retryAt) return null;
                _adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == Adapter);
                if (_adapter is null) throw new NetworkInformationException(2);     // ERROR_FILE_NOT_FOUND
            }
            var stats = _adapter.GetIPStatistics();
            _failing = false;
            return (stats.BytesSent, stats.BytesReceived);
        }
        catch (NetworkInformationException e)
        {
            // The adapter went away, or was replaced by one with a new index (as after a wake).
            if (!_failing) Log.Info($"Cannot read network adapter \"{Adapter}\" ({e.Message}); net.up and net.down show \"--\" until it is back.");
            _failing = true;
            _adapter = null;
            _retryAt = Environment.TickCount64 + RetryMs;
            return null;
        }
    }
}
