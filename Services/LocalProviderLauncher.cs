using System.Diagnostics;
using System.Net;

namespace Glint.Services;

internal sealed record ProviderLaunch(string Name, string Command);

/// <summary>Starts an explicitly configured local server and waits for its OpenAI-compatible API.</summary>
internal sealed class LocalProviderLauncher(EndpointInfo endpoint, ProviderLaunch launch)
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
    });

    // The application calls this controller from the UI dispatcher.
    private Task? _startup;
    private Process? _process;

    internal string Name => launch.Name;
    internal bool IsStarting => _startup is { IsCompleted: false };
    internal bool CanStop => _process is { HasExited: false };
    internal bool Matches(EndpointInfo other) => other.BaseUrl == endpoint.BaseUrl &&
        other.ApiKey == endpoint.ApiKey && other.Launch == launch;

    internal static bool IsLocal(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) &&
        url.Scheme is ("http" or "https") && url.IsLoopback;

    internal async Task<bool> IsReachableAsync(CancellationToken ct) => await ProbeAsync(ct) is not null;

    internal Task StartAndWaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsStarting) _startup = StartAsync();
        return _startup!.WaitAsync(ct);
    }

    private async Task StartAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var status = await ProbeAsync(timeout.Token);
            if (status is null && !CanStop)
            {
                _process?.Dispose();
                var startInfo = new ProcessStartInfo
                {
                    WorkingDirectory = BuiltinTools.WorkingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                if (OperatingSystem.IsWindows())
                {
                    startInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    startInfo.Arguments = $"/d /s /c \"{launch.Command}\"";
                }
                else
                {
                    BuiltinTools.ConfigureMacShell(startInfo, launch.Command);
                }
                _process = Process.Start(startInfo) ?? throw new AgentException($"Could not launch {Name}.");
            }

            while (status is null or < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
            {
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    throw new AgentException($"{Name} returned HTTP {(int)status} from /models. Check its API URL and key.");
                if (_process is { HasExited: true, ExitCode: not 0 } exited)
                    throw new AgentException($"{Name}'s launch command exited with code {exited.ExitCode}.");

                await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
                status = await ProbeAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new AgentException($"{Name}'s API did not become ready within two minutes.");
        }
    }

    internal async Task StopAsync()
    {
        if (IsStarting || _process is not { HasExited: false } process) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync(timeout.Token);
    }

    private async Task<HttpStatusCode?> ProbeAsync(CancellationToken ct)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.BaseUrl + "/models");
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {endpoint.ApiKey}");

        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probe.Token);
            return response.StatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
    }
}
