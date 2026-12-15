using Avalonia.Threading;
using Glint.Services;

namespace Glint;

public partial class App
{
    private readonly PromptTimers _timers = new();
    private readonly HashSet<Session> _sessions = [];
    private readonly DispatcherTimer _timerPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private TaskCompletionSource? _activeRun;
    private int _waitingRuns;

    // Both dispatch and run admission happen on the UI thread.
    private async Task EnterRunAsync(CancellationToken ct)
    {
        _waitingRuns++;
        try
        {
            while (_activeRun is { } active)
                await active.Task.WaitAsync(ct);

            ct.ThrowIfCancellationRequested();
            _activeRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        finally
        {
            _waitingRuns--;
        }
    }

    private void LeaveRun(bool scheduled)
    {
        var finished = _activeRun!;
        _activeRun = null;
        try
        {
            // Let an interactive prompt through between scheduled runs so it can manage timers.
            if (!scheduled || _waitingRuns == 0) DispatchDuePrompt(ignoreWaiters: true);
        }
        finally
        {
            finished.SetResult();
        }
    }

    private void DispatchDuePrompt(bool ignoreWaiters = false)
    {
        if (_activeRun is not null || (!ignoreWaiters && _waitingRuns > 0) || _connection is null ||
            _timers.TakeDue(DateTimeOffset.UtcNow) is not { } timer)
            return;

        var session = _sessions.FirstOrDefault(open => open.ConversationId == timer.Origin &&
            open.IsExpanded && !open.HasRun);
        if (session is null)
        {
            // Preserve a submitted prompt that's waiting for the global run slot.
            if (_compactSession is { IsExpanded: false, HasRun: true } waiting)
                waiting.Expand();
            session = _newSession!();
            SetCompactSession(session);
        }
        session.StartScheduled(timer.Prompt);
    }
}
