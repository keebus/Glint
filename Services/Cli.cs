using System.Reflection;

namespace Glint.Services;

/// <summary>Parsed command-line options, shared by Glint.exe (GUI) and Glint.Cli.exe (CLI).</summary>
public sealed record CliOptions
{
    public string? Workdir { get; init; }
    public string? Effort { get; init; }       // low | medium | high | xhigh | max
    public int? MaxRounds { get; init; }
    public int? ContextTokens { get; init; } // declared context window override (compaction)
    public bool Debug { get; init; }
    public string? LogPath { get; init; }       // implies Debug
    public bool Quiet { get; init; }
    public bool Stream { get; init; }
    public string? Prompt { get; init; }
    public bool PromptFromStdin { get; init; }
    public bool Help { get; init; }
    public bool ShowVersion { get; init; }

    /// <summary>Options parsed at startup; read by <see cref="App"/> for the GUI debug wiring.</summary>
    public static CliOptions Current { get; set; } = new();
}

/// <summary>Bad command line — the message is shown followed by the usage text.</summary>
public sealed class CliUsageException : Exception
{
    public CliUsageException(string message) : base(message) { }
}

/// <summary>
/// Command-line front end: argument parsing, usage texts and the headless run.
/// The parser is shared — Glint.exe (the resident agent) reads it for its small
/// GUI argument suite, Glint.Cli.exe runs the full CLI. In CLI mode the final
/// answer is the only thing on stdout (progress lines go to stderr), so
/// <c>Glint.Cli.exe "prompt" &gt; answer.md</c> captures just the reply.
/// </summary>
public static class Cli
{
    /// <summary>
    /// Parses the command line. Positional args: the first one that is an
    /// existing directory (and no --workdir was given) seeds the workdir — the
    /// legacy "Glint.exe D:\dev" behavior; anything else forms the prompt.
    /// </summary>
    public static CliOptions Parse(string[] args)
    {
        string? workdir = null, effort = null, logPath = null;
        int? maxRounds = null, contextTokens = null;
        bool debug = false, quiet = false, stream = false;
        bool help = false, version = false;
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h": case "--help": case "/?":
                    help = true; break;
                case "--version":
                    version = true; break;
                case "-d": case "--debug":
                    debug = true; break;
                case "-q": case "--quiet":
                    quiet = true; break;
                case "--stream":
                    stream = true; break;
                case "--log":
                    logPath = Require(args, ref i, "--log");
                    debug = true;
                    break;
                case "-w": case "--workdir":
                    workdir = Require(args, ref i, "--workdir");
                    if (!Directory.Exists(workdir))
                        throw new CliUsageException($"--workdir: directory not found: {workdir}");
                    break;
                case "-e": case "--effort":
                    effort = Require(args, ref i, "--effort").ToLowerInvariant();
                    if (!ThinkingEfforts.Standard.Levels.Contains(effort))
                        throw new CliUsageException(
                            $"--effort: expected low, medium, high, xhigh or max, got '{effort}'");
                    break;
                case "-m": case "--max-rounds":
                    string rounds = Require(args, ref i, "--max-rounds");
                    if (!int.TryParse(rounds, out int n) || n <= 0)
                        throw new CliUsageException(
                            $"--max-rounds: expected a positive integer, got '{rounds}'");
                    maxRounds = n;
                    break;
                case "--context-tokens":
                    string tokens = Require(args, ref i, "--context-tokens");
                    if (!int.TryParse(tokens, out int window) || window <= 0)
                        throw new CliUsageException(
                            $"--context-tokens: expected a positive integer, got '{tokens}'");
                    contextTokens = window;
                    break;
                case "--":
                    positional.AddRange(args[(i + 1)..]);
                    i = args.Length;
                    break;
                default:
                    if (args[i].Length > 1 && args[i].StartsWith('-'))
                        throw new CliUsageException($"unknown option: {args[i]}");
                    positional.Add(args[i]);
                    break;
            }
        }

        // Environment overrides for debug logging.
        var envDebug = Environment.GetEnvironmentVariable("GLINT_DEBUG");
        if (!string.IsNullOrWhiteSpace(envDebug) && envDebug is not ("0" or "false"))
            debug = true;
        var envLog = Environment.GetEnvironmentVariable("GLINT_LOG");
        if (logPath is null && !string.IsNullOrWhiteSpace(envLog))
        {
            logPath = envLog;
            debug = true;
        }

        // Positional args: the first one that is an existing directory (and no
        // --workdir was given) seeds the workdir — the legacy
        // "Glint.exe D:\dev" behavior. Anything else forms the prompt.
        string? prompt = null;
        foreach (var p in positional)
        {
            if (workdir is null && prompt is null && Directory.Exists(p))
            {
                workdir = Path.GetFullPath(p);
                continue;
            }
            prompt = prompt is null ? p : prompt + " " + p;
        }

        bool promptFromStdin = false;
        if (prompt == "-")
        {
            prompt = null;
            promptFromStdin = true;
        }

        return new CliOptions
        {
            Workdir = workdir,
            Effort = effort,
            MaxRounds = maxRounds,
            ContextTokens = contextTokens,
            Debug = debug,
            LogPath = logPath,
            Quiet = quiet,
            Stream = stream,
            Prompt = prompt,
            PromptFromStdin = promptFromStdin,
            Help = help,
            ShowVersion = version,
        };
    }

    internal static string ExecutableName => OperatingSystem.IsWindows() ? "Glint.Cli.exe" : "./Glint.Cli";
    private static string GuiExecutableName => OperatingSystem.IsWindows() ? "Glint.exe" : "./Glint";
    private static string LogDirectory => OperatingSystem.IsWindows() ? @"%TEMP%\Glint" : Path.Combine(Path.GetTempPath(), "Glint");

    /// <summary>Usage text for the headless CLI.</summary>
    public static void PrintCliUsage(TextWriter w)
    {
        w.WriteLine($"""
            Glint CLI — headless agent runs

            Usage:
              {ExecutableName} [options] <prompt>       run one prompt and print the answer
              echo "..." | {ExecutableName} [options]   run a prompt piped in on stdin
              {ExecutableName} [options] -              read the prompt from stdin

            Options:
              -w, --workdir <dir>      agent working directory (default: GLINT_WORKDIR, else user profile)
              -e, --effort <level>     thinking level: low | medium | high | xhigh | max
              -m, --max-rounds <n>     tool-round budget per run (default: 64)
                  --context-tokens <n> declared model context size for compaction (overrides settings; handy for testing with a small window)
              -d, --debug              write a full session log — thinking, tool calls and results
                  --log <path>         debug log file (implies --debug; default: {LogDirectory})
                  --stream             stream the reply to stdout while it generates
              -q, --quiet              suppress progress lines on stderr
              -h, --help               show this help
                  --version            show version

            Each leading '!' steps up from the model's default thinking level, up to max.
            --effort selects a level directly and passes any leading '!' through as text.

            The answer goes to stdout, progress to stderr — so
              {ExecutableName} "summarize README.md" > answer.md
            captures just the reply. Exit codes: 0 ok · 1 error · 2 usage · 130 cancelled.

            Environment:
              GLINT_BASE_URL / GLINT_API_KEY / GLINT_MODEL   automatic endpoint overrides
              GLINT_CONTEXT_TOKENS                           declared model context size (compaction)
              GLINT_WORKDIR                                  default agent working directory
              GLINT_DEBUG=1                                  enable debug logging
              GLINT_LOG=<path>                               debug log path (implies GLINT_DEBUG)
              GLINT_SEARCH_PROVIDER                          web_search provider (duckduckgo | searxng)
              GLINT_SEARXNG_URL                              SearXNG instance base URL (default http://127.0.0.1:8888)
            """);
    }

    /// <summary>Usage text for Glint.exe (the resident agent).</summary>
    public static void PrintGuiUsage(TextWriter w)
    {
        w.WriteLine($"""
            Glint — quick-run agent (resident app)

            Usage:
              {GuiExecutableName}                     start the resident agent (hotkey Ctrl+Alt+Shift+G)
              {GuiExecutableName} <directory>         start with <directory> as the agent workdir
              {GuiExecutableName} --debug             start with debug session logging enabled

            Options:
              -w, --workdir <dir>   agent working directory (default: GLINT_WORKDIR, else user profile)
              -d, --debug           log every session — thinking, tool calls and results — to {LogDirectory}
                  --log <path>      debug log path (implies --debug)
              -h, --help            show this help
                  --version         show version

            Use the CLI for scripts, pipes, or one-shot prompts:
              {ExecutableName} "summarize README.md"

            Environment:
              GLINT_BASE_URL / GLINT_API_KEY / GLINT_MODEL   automatic endpoint overrides
              GLINT_CONTEXT_TOKENS                           declared model context size (compaction)
              GLINT_WORKDIR                                  default agent working directory
              GLINT_DEBUG=1                                  enable debug logging
              GLINT_LOG=<path>                               debug log path (implies GLINT_DEBUG)
            """);
    }

    private static string ResolveExplicitEffort(ThinkingEfforts efforts, string name)
    {
        int level = Array.IndexOf(ThinkingEfforts.Standard.Levels, name);
        return level >= 0 ? efforts.Resolve(level) : name;
    }

    /// <summary>
    /// Runs one prompt headlessly: no windows, no hotkey, no single-instance
    /// mutex. The final answer goes to stdout; statuses go to stderr. In debug
    /// mode the full session log is written and its path reported.
    /// </summary>
    public static async Task<int> RunAsync(CliOptions opts)
    {
        // Prompt: argument, '-' or piped stdin. A redirected stdin is read
        // until EOF — standard pipe semantics for a dedicated CLI executable.
        string? prompt = opts.Prompt;
        if (prompt is null && opts.PromptFromStdin && !Console.IsInputRedirected)
        {
            prompt = Console.ReadLine(); // "-" at a terminal: read interactively
        }
        if (prompt is null && Console.IsInputRedirected)
        {
            try { prompt = await Console.In.ReadToEndAsync(); }
            catch { /* unreadable stdin — reported as "no prompt" below */ }
        }
        prompt = prompt?.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            await WarnAsync("no prompt — pass one as an argument, pipe it in, or use '-'");
            return 2;
        }

        var (modelPrompt, markers) = opts.Effort is null ? PromptEffort.Split(prompt) : (prompt, 0);
        if (string.IsNullOrWhiteSpace(modelPrompt))
        {
            await WarnAsync("empty prompt (the '!' marker alone is not a prompt)");
            return 2;
        }

        if (OperatingSystem.IsWindows()) ComputerUse.EnablePhysicalPixels();
        BuiltinTools.Configure(opts.Workdir);
        var workdir = BuiltinTools.WorkingDirectory;
        ModelSettings settings;
        EndpointInfo endpoint;
        LlmClient connection;
        try
        {
            settings = ModelSettings.Load(ModelSettings.FilePath);
            endpoint = settings.ResolveEndpoint();
            if (opts.ContextTokens is { } contextTokens)
                endpoint = endpoint with { ContextTokens = contextTokens };
            connection = new LlmClient(endpoint);
        }
        catch (Exception ex) when (ModelSettings.IsReadError(ex))
        {
            await WarnAsync($"could not read {ModelSettings.FilePath}: {ex.Message}");
            return 1;
        }
        using var llm = connection;
        var efforts = endpoint.ThinkingEfforts;
        var effort = opts.Effort is { } explicitEffort
            ? ResolveExplicitEffort(efforts, explicitEffort)
            : efforts.Resolve(PromptEffort.Step(efforts.DefaultLevel, markers));
        var tools = settings.CreateEnabledTools();
        var runner = new AgentRunner(llm, tools, workdir)
        {
            MaxRounds = opts.MaxRounds ?? AgentRunner.DefaultMaxRounds,
        };

        SessionLog? log = null;
        if (opts.Debug)
        {
            log = SessionLog.Create("cli", endpoint, workdir, effort, tools);
            runner.Log = log;
        }

        if (!opts.Quiet)
        {
            // Collapse repeated progress lines.
            string last = "";
            runner.StatusChanged += s =>
            {
                if (s == last) return;
                last = s;
                try { Console.Error.WriteLine(s); } catch { }
            };
        }

        if (opts.Stream)
        {
            bool wroteText = false;
            runner.DeltaText += d =>
            {
                try { Console.Out.Write(d); Console.Out.Flush(); wroteText = true; } catch { }
            };
            runner.StreamReset += () =>
            {
                if (wroteText) Console.Out.WriteLine();
                wroteText = false;
            };
        }

        using var cts = new CancellationTokenSource();
        bool firstCtrlC = true;
        void CancelRun(object? sender, ConsoleCancelEventArgs e)
        {
            if (!firstCtrlC) return;      // second Ctrl+C: let the process die
            firstCtrlC = false;
            e.Cancel = true;
            cts.Cancel();
        }
        Console.CancelKeyPress += CancelRun;

        int exit = 0;
        try
        {
            var final = await runner.RunAsync(llm, modelPrompt, cts.Token, effort, models: settings);
            if (opts.Stream) Console.Out.WriteLine(); // end the streamed line
            else Console.Out.WriteLine(final);
        }
        catch (OperationCanceledException)
        {
            exit = 130;
            await WarnAsync("cancelled");
        }
        catch (Exception ex)
        {
            exit = 1;
            await WarnAsync($"error: {ex.Message}");
        }
        finally
        {
            Console.CancelKeyPress -= CancelRun;
            if (log is not null)
            {
                var path = opts.LogPath ?? log.DefaultPath;
                try
                {
                    log.Write(path);
                    await WarnAsync($"debug log: {path}");
                }
                catch (Exception ex)
                {
                    await WarnAsync($"debug log write failed: {ex.Message}");
                }
            }
        }

        return exit;
    }

    private static string Require(string[] args, ref int i, string name)
    {
        if (i + 1 >= args.Length)
            throw new CliUsageException($"{name}: missing value");
        return args[++i];
    }

    private static async Task WarnAsync(string message)
    {
        try { await Console.Error.WriteLineAsync("glint: " + message); }
        catch { /* no stderr */ }
    }

    /// <summary>Assembly version string for --version.</summary>
    public static string VersionString()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return $"Glint {v?.ToString(3) ?? "dev"}";
    }
}
