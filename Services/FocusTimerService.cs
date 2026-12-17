using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Zero-idle-CPU Focus / Pomodoro countdown timer with resting pill display and completion alert.
/// </summary>
public sealed class FocusTimerService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private TimeSpan _totalDuration = TimeSpan.FromMinutes(25);
    private TimeSpan _remaining = TimeSpan.FromMinutes(25);
    private int _breakMinutes = 5;
    private bool _isRunning;
    private bool _disposed;

    public FocusTimerState Current => new(_isRunning, _remaining, _totalDuration, _breakMinutes);
    public event Action<FocusTimerState>? StateChanged;
    public event Action? Completed;

    public FocusTimerService(Dispatcher dispatcher, int defaultMinutes = 25, int breakMinutes = 5)
    {
        int mins = Math.Clamp(defaultMinutes, 1, 180);
        _totalDuration = TimeSpan.FromMinutes(mins);
        _remaining = _totalDuration;
        _breakMinutes = Math.Clamp(breakMinutes, 1, 60);

        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += OnTick;
    }

    public void ToggleStartPause()
    {
        if (_disposed) return;
        if (_isRunning)
        {
            _isRunning = false;
            _timer.Stop();
        }
        else
        {
            if (_remaining <= TimeSpan.Zero)
            {
                _remaining = _totalDuration;
            }
            _isRunning = true;
            _timer.Start();
        }
        StateChanged?.Invoke(Current);
    }

    public void AdjustMinutes(int deltaMinutes)
    {
        if (_disposed) return;
        TimeSpan next = _remaining + TimeSpan.FromMinutes(deltaMinutes);
        if (next < TimeSpan.FromMinutes(1)) next = TimeSpan.FromMinutes(1);
        if (next > TimeSpan.FromMinutes(180)) next = TimeSpan.FromMinutes(180);
        _remaining = next;
        if (!_isRunning)
        {
            _totalDuration = next;
        }
        else if (next > _totalDuration)
        {
            _totalDuration = next;
        }
        StateChanged?.Invoke(Current);
    }

    public void Reset()
    {
        if (_disposed) return;
        _isRunning = false;
        _timer.Stop();
        _remaining = _totalDuration;
        StateChanged?.Invoke(Current);
    }

    public void CyclePreset()
    {
        if (_disposed || _isRunning) return;
        int curMins = (int)Math.Round(_totalDuration.TotalMinutes);
        var (nextMins, nextBreak) = curMins switch
        {
            25 => (50, 10),
            50 => (75, 5),
            _ => (25, 5)
        };
        _totalDuration = TimeSpan.FromMinutes(nextMins);
        _remaining = _totalDuration;
        _breakMinutes = nextBreak;
        StateChanged?.Invoke(Current);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_isRunning || _disposed) return;

        if (_remaining.TotalSeconds <= 1)
        {
            _remaining = TimeSpan.Zero;
            _isRunning = false;
            _timer.Stop();
            StateChanged?.Invoke(Current);
            Completed?.Invoke();
            return;
        }

        _remaining -= TimeSpan.FromSeconds(1);
        StateChanged?.Invoke(Current);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
    }
}
