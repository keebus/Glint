using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Glint.Services;
using Glint.Windows;

namespace Glint;

public partial class App : Application
{
    private PromptBar? _bar;
    private ProgressOverlay? _progress;
    private ResponseWindow? _response;
    private HotkeyListener? _hotkeys;
    private ComputerUseFrame? _computerFrame;

    private AgentRunner? _runner;
    private LlmClient? _llm;
    private CancellationTokenSource? _cts;

    // Generated once per session (first reply) from the conversation; null
    // means the header falls back to a summary of the latest prompt.
    private string? _title;

    // Bumped whenever the session is destroyed (hotkey invocation). Runs
    // started in an older session discard their results instead of
    // corrupting the new one.
    private int _sessionGen;

    // True while a run continues inside the session window: progress then
    // streams there instead of the top window, and nothing else appears.
    private bool _continueMode;

    // Prompt of the run in flight — used when the first run is promoted into
    // the session window mid-flight (↵/click on the focused top window).
    private string? _runPrompt;

    // True when the first run (started from the prompt bar) was promoted into
    // the session window while still running: status and streaming then follow
    // it there instead of the top window, and the finished reply lands in the
    // transcript instead of the summary card.
    private bool _runInSession;

    // State of the current session, mirrored in the session window.
    private string? _lastResponse;
    private string _lastPrompt = "";
    private string _transcript = "";

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();

        var endpoint = OpenCodeEndpoint.Resolve();
        var llm = new LlmClient(endpoint);
        _llm = llm;
        var tools = BuiltinTools.Create();

        // One runner for the whole app life; each hotkey invocation starts a
        // fresh session — Glint keeps exactly one session at a time.
        _runner = new AgentRunner(llm, tools, BuiltinTools.WorkingDirectory);
        _runner.StatusChanged += s => Dispatcher.UIThread.Post(() =>
        {
            if (_continueMode) _response?.SetStatus(s);
            else _progress?.SetStatus(s);
        });
        _runner.DeltaText += d => Dispatcher.UIThread.Post(() =>
        {
            if (_continueMode) _response?.AppendStream(d);
            else _progress?.AppendStream(d);
        });
        _runner.StreamReset += () => Dispatcher.UIThread.Post(() =>
        {
            if (_continueMode) _response?.ClearStream();
            else _progress?.ClearStream();
        });

        // While the agent drives the computer, frame the whole screen in blue
        // (ChatGPT-style) so it's always obvious the machine is being operated.
        _computerFrame = new ComputerUseFrame();
        _runner.ComputerUsed += () => Dispatcher.UIThread.Post(ShowComputerFrame);

        _bar = new PromptBar();
        _bar.Submitted += OnPromptSubmitted;
        _bar.Dismissed += CloseGlint;

        _progress = new ProgressOverlay();
        _progress.Clicked += OnSummaryClicked;
        _progress.Dismissed += CloseGlint;

        _response = new ResponseWindow();
        _response.ContinueSubmitted += OnContinueSubmitted;
        _response.Dismissed += CloseGlint;

        _hotkeys = new HotkeyListener();
        _hotkeys.Pressed += () => Dispatcher.UIThread.Post(OnHotkeyPressed);
        // Real-keyboard Esc while the computer-use frame is up = interrupt:
        // the one close path, killing the run and its model request at once.
        // (Injected keys never reach here — the hook lets them through.)
        _hotkeys.EscapePressed += () => Dispatcher.UIThread.Post(() =>
        {
            if (_hotkeys.ComputerUseArmed) CloseGlint();
        });
        _hotkeys.Start();

        if (!_hotkeys.Registered)
            _progress.ShowSummary("Ctrl+Shift+H is already used by another app — hotkey not registered.");
    }

    private void OnHotkeyPressed()
    {
        // Pressing the hotkey while the bar is open closes it (same as Esc).
        if (_bar is { IsVisible: true })
        {
            _bar.Hide();
            return;
        }

        // One invocation = one clean slate: cancel any run in flight,
        // close the current session, then show the bar.
        CloseGlint();
        ShowBar();
    }

    /// <summary>
    /// The one way Glint closes: cancels any run in flight (the model request
    /// with it), wipes the session and hides every window plus the computer-use
    /// frame. Every close affordance routes here — Esc or click-away on the
    /// prompt bar, Esc/right-click on the top window, Esc/✕ on the session
    /// window — as does the hotkey's clean slate. So a window hiding through a
    /// close action always means Glint closed and nothing is left alive; the
    /// only hides that aren't closes are a live session's internal transitions
    /// (bar → overlay → session window).
    /// </summary>
    private void CloseGlint()
    {
        if (_cts is { IsCancellationRequested: false })
            _cts.Cancel();

        _sessionGen++;
        _continueMode = false;
        _runInSession = false;
        _runPrompt = null;
        _runner?.BeginSession();
        _transcript = "";
        _lastResponse = null;
        _lastPrompt = "";
        _title = null;
        _bar?.Hide();
        _progress?.End();
        _response?.Hide();
        HideComputerFrame();
    }

    // Computer-use mode = blue frame up + real-keyboard Esc armed as the
    // interrupt (the hook ignores injected keys, so the agent's own Esc
    // presses in the app it drives keep working).
    private void ShowComputerFrame()
    {
        _computerFrame?.Show();
        if (_hotkeys is not null) _hotkeys.ComputerUseArmed = true;
    }

    private void HideComputerFrame()
    {
        _computerFrame?.Hide();
        if (_hotkeys is not null) _hotkeys.ComputerUseArmed = false;
    }

    private void ShowBar()
    {
        if (_bar is null) return;
        _bar.Reset();
        _bar.Present();
    }

    private async void OnPromptSubmitted(string prompt)
    {
        _bar?.Hide();
        _response?.Hide();

        await RunAgentAsync(prompt, continueSession: false);
    }

    private void OnContinueSubmitted(string prompt)
    {
        if (_cts is not null) return; // a run is already in flight
        _ = RunAgentAsync(prompt, continueSession: true);
    }

    private async Task RunAgentAsync(string prompt, bool continueSession)
    {
        if (_runner is null) return;

        int gen = _sessionGen;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _continueMode = continueSession;
        _runPrompt = prompt;
        _runInSession = false;

        // A leading "!" marks a high-thinking-effort run; the marker itself is
        // not part of the prompt the model sees.
        string trimmed = prompt.TrimStart();
        bool highEffort = trimmed.StartsWith('!');
        string modelPrompt = (highEffort ? trimmed[1..] : prompt).TrimStart();
        string effort = highEffort ? "high" : "medium";

        if (continueSession)
            _response?.BeginRun(prompt);   // everything happens in the window
        else
            _progress?.Begin();

        try
        {
            var final = await _runner.RunAsync(modelPrompt, cts.Token, effort);
            if (gen != _sessionGen) return; // session destroyed meanwhile — drop the result

            _lastResponse = final;
            _lastPrompt = prompt;
            _transcript = AppendExchange(_transcript, prompt, final);

            if (continueSession || _runInSession)
            {
                _response?.UpdateTranscript(prompt, _transcript);
            }
            else
            {
                // The top window becomes the summary card — no toast.
                // Markdown excerpt: keeps the reply's opening structure intact.
                _progress?.ShowSummary(Strings.Excerpt(final, 320));
            }

            // One-shot title for the session window header (first reply; a
            // promoted run counts as the first reply too).
            if (!continueSession && _title is null) _ = GenerateTitleAsync(prompt, final, gen);
        }
        catch (OperationCanceledException)
        {
            if (gen != _sessionGen) return; // cancelled by the invocation that reset everything

            if (continueSession || _runInSession)
            {
                if (_response is { IsVisible: true }) _response?.ShowCancelled();
            }
            else
            {
                _progress?.End();
            }
        }
        catch (Exception ex)
        {
            if (gen != _sessionGen) return;

            var message = $"Glint run failed.\n\n{ex.Message}";

            _lastResponse = message;
            _lastPrompt = prompt;
            _transcript = AppendExchange(_transcript, prompt, message);

            if (continueSession || _runInSession)
            {
                _response?.UpdateTranscript(prompt, _transcript);
                if (_response is { IsVisible: false })
                    _progress?.ShowSummary("Run failed — click for details.");
            }
            else
            {
                _progress?.ShowSummary("Run failed — click for details.");
            }
        }
        finally
        {
            if (gen == _sessionGen)
            {
                _continueMode = false;
                _runInSession = false;
                _runPrompt = null;
                _response?.EndRun();
                HideComputerFrame(); // the agent stopped driving the computer
            }
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();
        }
    }

    private void OnSummaryClicked()
    {
        // A run is in flight and still on the top window: promote it into the
        // session window whatever stage it's at — the prompt bar's run moves
        // there, status and streaming follow it, and the finished reply lands
        // in the transcript. (A cancelled run was already destroyed: skip.)
        if (_cts is { IsCancellationRequested: false })
        {
            if (_runInSession) return; // already promoted

            var prompt = _runPrompt ?? "";
            _progress?.End();
            _runInSession = true;
            _continueMode = true;
            _response?.Present(prompt, "");
            _response?.BeginRun(prompt);
            return;
        }

        if (_lastResponse is null)
        {
            // Nothing to open (e.g. the startup hotkey-conflict warning): click just dismisses.
            _progress?.End();
            return;
        }

        _progress?.End();
        _response?.Present(_lastPrompt, _transcript);
        _response?.SetRunning(false);
    }

    /// <summary>
    /// One-shot title request for the session window header: asks the model
    /// for a very short title of the first exchange. Best effort — on any
    /// failure the header keeps its prompt-summary fallback.
    /// </summary>
    private async Task GenerateTitleAsync(string prompt, string response, int gen)
    {
        if (_llm is null) return;
        try
        {
            var conversation =
                $"User: {prompt}\nAssistant: {Strings.Excerpt(response, 1000)}";
            var turn = await _llm.ChatAsync(new List<ChatMessage>
            {
                ChatMessage.Of("system",
                    "You name conversations. Reply with ONLY a short title for the " +
                    "conversation below: at most 6 words, no quotes, no trailing " +
                    "punctuation, in the conversation's language."),
                ChatMessage.Of("user", conversation),
            }, Array.Empty<ToolSpec>(), onDelta: null, onReasoning: null, CancellationToken.None);

            if (gen != _sessionGen) return; // session destroyed meanwhile

            var title = turn.Content
                .Trim()
                .Trim('"', '\'', '`', '*', '#')
                .ReplaceLineEndings(" ")
                .Trim();
            if (title.Length == 0) return;
            title = Strings.Trunc(title, 60);

            _title = title;
            Dispatcher.UIThread.Post(() =>
            {
                if (gen == _sessionGen) _response?.SetTitle(title);
            });
        }
        catch
        {
            // title is cosmetic; the fallback stands
        }
    }

    private static string AppendExchange(string existing, string prompt, string response) =>
        string.IsNullOrEmpty(existing)
            ? $"❯ {prompt}\n\n{response}"
            : existing.TrimEnd() + "\n\n" + $"❯ {prompt}\n\n{response}";
}