using System.Text.Json;

namespace ShellyWatchdog;

/// <summary>What the worker is currently doing, for the control app.</summary>
public sealed class WatchdogState
{
    private readonly object _lock = new();
    private readonly StatusInfo _status = new();

    public void Update(Action<StatusInfo> change)
    {
        lock (_lock) change(_status);
    }

    public StatusInfo Snapshot()
    {
        lock (_lock) return _status.Clone();
    }
}

/// <summary>Lets other parts of the service interrupt the worker's waiting.</summary>
public sealed class WorkerSignal
{
    private readonly SemaphoreSlim _wake = new(0);
    private int _manualCycle;

    /// <summary>Run the next check now (settings changed, or "check now" in the control app).</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>The power was cut from the control app: the worker has to give the router time to boot.</summary>
    public void ManualCycle()
    {
        Interlocked.Exchange(ref _manualCycle, 1);
        Wake();
    }

    public bool TakeManualCycle() => Interlocked.Exchange(ref _manualCycle, 0) == 1;

    /// <summary>Waits for the timeout or until woken, whichever comes first.</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _wake.WaitAsync(timeout, ct);
}

/// <summary>Timestamps of the automatic power cycles, kept in state.json (limit per hour).</summary>
public sealed class CycleHistory
{
    private readonly object _lock = new();
    private readonly string _file;

    public CycleHistory(string dataDirectory) => _file = Path.Combine(dataDirectory, "state.json");

    public List<DateTimeOffset> Recent()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_file)) return new();
                var all = JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(_file)) ?? new();
                var cut = DateTimeOffset.Now.AddHours(-1);
                return all.Where(d => d > cut).ToList();
            }
            catch
            {
                return new();
            }
        }
    }

    /// <summary>Records a power cycle. Throws if the file cannot be written.</summary>
    public void Add()
    {
        lock (_lock)
        {
            var list = Recent();
            list.Add(DateTimeOffset.Now);
            File.WriteAllText(_file, JsonSerializer.Serialize(list));
        }
    }
}
