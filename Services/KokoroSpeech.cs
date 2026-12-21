using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Glint.Services;

internal static class KokoroSpeech
{
    private const string Releases = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    private const string RuntimeVersion = "1.13.5";
    private static readonly Package Model = new("kokoro-int8-multi-lang-v1_0", "tts-models", 132353410,
        "72C347230107EF8A31098EC4D468A605244BEEF5F1ED00DB97EFA13518800653",
        ["model.int8.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "espeak-ng-data/phontab"]);
    private static readonly string[] WindowsLibraries = ["lib/sherpa-onnx-c-api.dll", "lib/onnxruntime.dll",
        "lib/onnxruntime_providers_shared.dll"];
    private static readonly Lazy<HttpClient> Http = new(() => new HttpClient());
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    internal static async Task<byte[]> SynthesizeAsync(string text, int ratePercent, CancellationToken ct)
    {
        var executable = SummarySpeech.EnginePath("Glint.Kokoro");
        var runtime = RuntimePackage();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        try
        {
            string runtimeDirectory, modelDirectory;
            await InstallGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var root = Path.Combine(BuiltinTools.DataDirectory, "voice");
                runtimeDirectory = await InstallAsync(root, runtime, token).ConfigureAwait(false);
                modelDirectory = await InstallAsync(root, Model, token).ConfigureAwait(false);
            }
            finally { InstallGate.Release(); }

            var start = new ProcessStartInfo(executable) { WorkingDirectory = modelDirectory };
            // Windows resolves dependent DLLs relative to this path and needs native separators.
            start.ArgumentList.Add(Path.GetFullPath(Path.Combine(runtimeDirectory, runtime.Files[0])));
            start.ArgumentList.Add(ratePercent.ToString(CultureInfo.InvariantCulture));
            return await SummarySpeech.RunEngineAsync(start,
                (input, cancel) => input.WriteAsync(Encoding.UTF8.GetBytes(text), cancel).AsTask(),
                "Kokoro", token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Kokoro speech preparation timed out.");
        }
    }

    private static Package RuntimePackage()
    {
        var (platform, size, hash, files) = (OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture) switch
        {
            (true, Architecture.X64) => ("win-x64-shared-MT-Release-lib", 7891281,
                "E7092ADD4A05013043B5C7F0FA4CCD3DE9CF2840A51B6501CAF20C03086D2B97", WindowsLibraries),
            (true, Architecture.Arm64) => ("win-arm64-shared-MT-Release-lib", 7452207,
                "118F61196C26E43CF802B135A2C6637CD520C38A8ECDB520718B20D449CAC", WindowsLibraries),
            (false, Architecture.X64 or Architecture.Arm64) when OperatingSystem.IsMacOS() =>
                ("osx-universal2-shared-lib", 18321212,
                    "79B1635418E1EC0EC2F72F7A2BDA1467914CBB9A9E411B5B4800D97FC1110598",
                    new[] { "lib/libsherpa-onnx-c-api.dylib", "lib/libonnxruntime.dylib" }),
            _ => throw new PlatformNotSupportedException("Kokoro needs a supported 64-bit Windows or macOS build."),
        };
        return new($"sherpa-onnx-v{RuntimeVersion}-{platform}", $"v{RuntimeVersion}", size, hash, files);
    }

    private static async Task<string> InstallAsync(string root, Package package, CancellationToken ct)
    {
        var destination = Path.Combine(root, package.Name);
        if (package.IsComplete(destination)) return destination;

        var staging = Directory.CreateDirectory(Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N")));
        try
        {
            var archive = Path.Combine(staging.FullName, package.Name + ".tar.bz2");
            await DownloadAsync(package, archive, ct).ConfigureAwait(false);
            var contents = staging.CreateSubdirectory("contents").FullName;
            await ExtractAsync(archive, contents, ct).ConfigureAwait(false);
            if (!package.IsComplete(contents))
                throw new InvalidDataException($"The Kokoro package {package.Name} is incomplete.");
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            Directory.Move(contents, destination);
            return destination;
        }
        finally { staging.Delete(recursive: true); }
    }

    private static async Task DownloadAsync(Package package, string archive, CancellationToken ct)
    {
        using var response = await Http.Value.GetAsync($"{Releases}{package.Tag}/{package.Name}.tar.bz2",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long length = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            length += read;
            if (length > package.Size) break;
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (length != package.Size || Convert.ToHexString(hash.GetHashAndReset()) != package.Hash)
            throw new InvalidDataException($"The downloaded Kokoro package failed verification ({package.Name}).");
    }

    private static async Task ExtractAsync(string archive, string destination, CancellationToken ct)
    {
        var tar = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "/usr/bin/tar";
        var start = new ProcessStartInfo(tar)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList = { "-xf", archive, "-C", destination, "--strip-components", "1" },
        };
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not unpack Kokoro.");
        using var interrupt = SummarySpeech.StopOnCancellation(process, ct);
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        var details = await errors.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new IOException("Could not unpack Kokoro. " + Strings.Summarize(details, 160));
    }

    private sealed record Package(string Name, string Tag, long Size, string Hash, string[] Files)
    {
        internal bool IsComplete(string path) => Files.All(file => File.Exists(Path.Combine(path, file)));
    }
}
