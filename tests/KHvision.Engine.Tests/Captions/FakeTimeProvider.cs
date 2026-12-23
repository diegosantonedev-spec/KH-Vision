namespace KHvision.Engine.Tests.Captions;

/// <summary>
/// FakeTimeProvider deterministico con supporto completo a CreateTimer() per guidare
/// Task.Delay(TimeSpan, TimeProvider, CancellationToken) senza attese reali.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset? initialUtcNow = null)
    {
        _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp()
    {
        lock (_sync)
        {
            return _utcNow.UtcTicks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta));
        }

        List<(TimerCallback Callback, object? State)> dueCallbacks = [];
        lock (_sync)
        {
            _utcNow = _utcNow.Add(delta);
            CollectDueLocked(dueCallbacks);
        }

        InvokeCallbacks(dueCallbacks);
    }

    private void RegisterOrUpdate(FakeTimer timer, DateTimeOffset? nextFireUtc, TimeSpan period)
    {
        List<(TimerCallback Callback, object? State)> dueCallbacks = [];
        lock (_sync)
        {
            timer.NextFireUtc = nextFireUtc;
            timer.Period = period;
            if (nextFireUtc.HasValue && !_timers.Contains(timer))
            {
                _timers.Add(timer);
            }
            else if (!nextFireUtc.HasValue)
            {
                _timers.Remove(timer);
            }

            CollectDueLocked(dueCallbacks);
        }

        InvokeCallbacks(dueCallbacks);
    }

    private void Remove(FakeTimer timer)
    {
        lock (_sync)
        {
            timer.NextFireUtc = null;
            _timers.Remove(timer);
        }
    }

    private void CollectDueLocked(List<(TimerCallback Callback, object? State)> dueCallbacks)
    {
        for (int i = _timers.Count - 1; i >= 0; i--)
        {
            FakeTimer timer = _timers[i];
            if (timer.IsDisposed || !timer.NextFireUtc.HasValue)
            {
                _timers.RemoveAt(i);
                continue;
            }

            if (timer.NextFireUtc.Value <= _utcNow)
            {
                dueCallbacks.Add((timer.Callback, timer.State));
                if (timer.Period == Timeout.InfiniteTimeSpan || timer.Period <= TimeSpan.Zero)
                {
                    timer.NextFireUtc = null;
                    _timers.RemoveAt(i);
                }
                else
                {
                    timer.NextFireUtc = _utcNow.Add(timer.Period);
                }
            }
        }
    }

    private static void InvokeCallbacks(List<(TimerCallback Callback, object? State)> dueCallbacks)
    {
        for (int i = 0; i < dueCallbacks.Count; i++)
        {
            dueCallbacks[i].Callback(dueCallbacks[i].State);
        }
    }

    private sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider _owner;

        public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            Callback = callback;
            State = state;
        }

        public TimerCallback Callback { get; }
        public object? State { get; }
        public DateTimeOffset? NextFireUtc { get; set; }
        public TimeSpan Period { get; set; }
        public bool IsDisposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (IsDisposed)
            {
                return false;
            }

            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                _owner.RegisterOrUpdate(this, null, period);
                return true;
            }

            DateTimeOffset fireAt = _owner.GetUtcNow().Add(dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime);
            _owner.RegisterOrUpdate(this, fireAt, period);
            return true;
        }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            _owner.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
