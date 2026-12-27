using System.Diagnostics;

namespace WTT_BundleMaster.Services;

public enum BundleStage { Scanning, Indexing, Processing, Checking, Complete, Stopped }

public sealed record BundleProgress(BundleStage Stage, int Completed, int Total, int Workers,
    int Active, int Updated, int Failed, string File, TimeSpan Elapsed)
{
    public int Percent => Total == 0 ? 0 : (int)(Completed * 100L / Total);
}

// Workers only update counters. Publish a consistent snapshot at stage boundaries
// and at most five times a second during a stage, even for very small files.
internal sealed class BundleTracker(int workers, Action<BundleProgress> publish)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<string> _active = new();
    private BundleStage _stage;
    private int _total, _completed, _updated, _failed;
    private long _nextUpdate;

    public TimeSpan Elapsed => _clock.Elapsed;

    public void SetStage(BundleStage stage, int? total = null)
    {
        lock (_active)
        {
            _stage = stage;
            if (total.HasValue)
            {
                _total = total.Value;
                _completed = 0;
            }
            Update(force: true);
        }
    }

    public void Start(string file)
    {
        lock (_active)
        {
            _active.Add(file);
            Update();
        }
    }

    public void Finish(string file, bool updated = false, bool failed = false)
    {
        lock (_active)
        {
            _active.Remove(file);
            _completed++;
            if (updated) _updated++;
            if (failed) _failed++;
            Update();
        }
    }

    public void Tick()
    {
        lock (_active) Update();
    }

    private void Update(bool force = false)
    {
        var elapsed = _clock.Elapsed;
        if (!force && elapsed.TotalMilliseconds < _nextUpdate) return;
        _nextUpdate = (long)elapsed.TotalMilliseconds + 200;
        publish(new BundleProgress(_stage, _completed, _total, Math.Min(_total, workers),
            _active.Count, _updated, _failed, _active.FirstOrDefault() ?? "", elapsed));
    }
}
