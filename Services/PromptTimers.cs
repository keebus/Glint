namespace Glint.Services;

internal sealed record PromptTimer(Guid Id, Guid? Origin, string Prompt, DateTimeOffset DueAt, TimeSpan? Repeat);

/// <summary>Timers belong to the desktop process. Tool calls can access them from worker threads.</summary>
internal sealed class PromptTimers
{
    private readonly object _gate = new();
    private readonly List<PromptTimer> _timers = [];

    public PromptTimer Add(Guid? origin, string prompt, DateTimeOffset dueAt, TimeSpan? repeat)
    {
        var timer = new PromptTimer(Guid.NewGuid(), origin, prompt, dueAt, repeat);
        lock (_gate) _timers.Add(timer);
        return timer;
    }

    public PromptTimer[] List()
    {
        lock (_gate) return _timers.OrderBy(timer => timer.DueAt).ToArray();
    }

    public bool Cancel(Guid id)
    {
        lock (_gate) return _timers.RemoveAll(timer => timer.Id == id) != 0;
    }

    public PromptTimer? TakeDue(DateTimeOffset now)
    {
        lock (_gate)
        {
            int index = -1;
            for (int i = 0; i < _timers.Count; i++)
            {
                if (_timers[i].DueAt <= now && (index < 0 || _timers[i].DueAt < _timers[index].DueAt))
                    index = i;
            }

            if (index < 0) return null;
            var timer = _timers[index];
            if (timer.Repeat is { } interval)
            {
                // Skip missed ticks and keep the original cadence.
                long elapsed = (now - timer.DueAt).Ticks;
                _timers[index] = timer with { DueAt = now.AddTicks(interval.Ticks - elapsed % interval.Ticks) };
            }
            else
            {
                _timers.RemoveAt(index);
            }
            return timer;
        }
    }
}
