using System.Reflection;

namespace Glint.Services;

/// <summary>Parsed command-line options, shared by Glint.exe (GUI) and Glint.Cli.exe (CLI).</summary>
public sealed record CliOptions
{
    public string? Workdir { get; init; }
    public string? Effort { get; init; }       // low | medium | high | max
    public int? MaxRounds { get; init; }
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
        int? maxRounds = null;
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
                    if (effort is not ("low" or "medium" or "high" or "max"))
                        throw new CliUsageException(
                            $"--effort: expected low, medium, high or max, got '{effort}'");
                    break;
                case "-m": case "--max-rounds":
                    string rounds = Require(args, ref i, "--max-rounds");
                    if (!int.TryParse(rounds, out int n) || n <= 0)
                        throw new CliUsageException(
                            $"--max-rounds: expected a positive integer, got '{rounds}'");
                    maxRounds = n;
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
        if (!string.IsNullOrWhiteSpace(envLog))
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
              -e, --effort <level>     reasoning effort: low | medium | high | max (default: low)
              -m, --max-rounds <n>     tool-round budget per run (default: 64)
              -d, --debug              write a full session log — thinking, tool calls and results
                  --log <path>         debug log file (implies --debug; default: {LogDirectory})
                  --stream             stream the reply to stdout while it generates
              -q, --quiet              suppress progress lines on stderr
              -h, --help               show this help
                  --version            show version

            A leading '!' steps the reasoning effort up: ! medium · !! high · !!! max
            (default low; ignored when --effort is given).

            The answer goes to stdout, progress to stderr — so
              {ExecutableName} "summarize README.md" > answer.md
            captures just the reply. Exit codes: 0 ok · 1 error · 2 usage · 130 cancelled.

            Environment:
              GLINT_BASE_URL / GLINT_API_KEY / GLINT_MODEL   automatic endpoint overrides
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
              {GuiExecutableName}                     start the resident agent (hotkey Ctrl+Shift+H)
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
              GLINT_WORKDIR                                  default agent working directory
              GLINT_DEBUG=1                                  enable debug logging
              GLINT_LOG=<path>                               debug log path (implies GLINT_DEBUG)
            """);
    }

    /// <summary>
    /// Runs one prompt headlessly: no windows, no hotkey, no single-instance
    /// mutex. The final answer goes to stdout; statuses go to stderr. In debug
    /// mode the full session log is written and its path reported.
    /// </summary>
    public static async Task<int> RunAsync(CliOptions opts)
    {
        if (OperatingSystem.IsWindows()) ComputerUse.EnablePhysicalPixels();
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

        // Leading "!" markers step the effort up (! medium · !! high · !!! max;
        // same convention as the GUI), unless --effort was given explicitly.
        // The markers are not part of the prompt the model sees (PromptEffort
        // owns the rule).
        var (modelPrompt, effort) = PromptEffort.Split(prompt, opts.Effort);
        if (string.IsNullOrWhiteSpace(modelPrompt))
        {
            await WarnAsync("empty prompt (the '!' marker alone is not a prompt)");
            return 2;
        }

        BuiltinTools.Configure(opts.Workdir);
        var workdir = BuiltinTools.WorkingDirectory;
        ModelSettings settings;
        EndpointInfo endpoint;
        try
        {
            settings = ModelSettings.Load(ModelSettings.FilePath);
            endpoint = settings.ResolveEndpoint();
        }
        catch (Exception ex) when (ModelSettings.IsReadError(ex))
        {
            await WarnAsync($"could not read {ModelSettings.FilePath}: {ex.Message}");
            return 1;
        }
        var llm = new LlmClient(endpoint);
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
            // Collapse repeated statuses: reasoning tokens all report
            // "Thinking…", and printing each delta would flood stderr.
            string last = "";
            runner.StatusChanged += s =>
            {
                if (s == last) return;
                last = s;
                try { Console.Error.WriteLine(s); } catch { }
            };
        }

        if (opts.Stream)
            runner.DeltaText += d => { try { Console.Out.Write(d); Console.Out.Flush(); } catch { } };

        using var cts = new CancellationTokenSource();
        bool firstCtrlC = true;
        Console.CancelKeyPress += (_, e) =>
        {
            if (!firstCtrlC) return;      // second Ctrl+C: let the process die
            firstCtrlC = false;
            e.Cancel = true;
            cts.Cancel();
        };

        int exit = 0;
        try
        {
            var final = await runner.RunAsync(modelPrompt, cts.Token, effort);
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
