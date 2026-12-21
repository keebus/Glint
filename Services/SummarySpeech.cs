using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace Glint.Services;

[JsonConverter(typeof(JsonStringEnumConverter<VoiceModel>))]
internal enum VoiceModel { DarianPico, DarianNano, DarianClear, Kokoro }

internal sealed record VoiceSettings(bool Enabled = false, int RatePercent = 100, VoiceModel Model = VoiceModel.DarianPico)
{
    internal static readonly VoiceSettings Default = new();
}

internal static class SummarySpeech
{
    private static readonly SemaphoreSlim Playback = new(1, 1);

    internal static Task<byte[]> SynthesizeAsync(string text, VoiceSettings voice, CancellationToken ct) =>
        voice.Model == VoiceModel.Kokoro
            ? KokoroSpeech.SynthesizeAsync(text, voice.RatePercent, ct)
            : DarianSpeech.SynthesizeAsync(text, voice.Model, voice.RatePercent, ct);

    internal static string EnginePath(string name)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        if (!File.Exists(executable)) throw new IOException($"The speech engine {name} is missing.");
        return executable;
    }

    internal static async Task<byte[]> RunEngineAsync(ProcessStartInfo start,
        Func<Stream, CancellationToken, Task> sendInput, string voiceName, CancellationToken ct)
    {
        start.RedirectStandardInput = true;
        start.StandardInputEncoding = new UTF8Encoding(false);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {voiceName}.");
        using var interrupt = StopOnCancellation(process, ct);
        using var wave = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(WriteInputAsync(), process.StandardOutput.BaseStream.CopyToAsync(wave, ct),
            errors, process.WaitForExitAsync(ct)).ConfigureAwait(false);
        if (process.ExitCode != 0 || wave.Length <= 44)
        {
            var detail = Strings.Summarize(await errors.ConfigureAwait(false), 200);
            throw new IOException(detail.Length == 0 ? $"{voiceName} could not turn this summary into speech." : detail);
        }
        return wave.ToArray();

        async Task WriteInputAsync()
        {
            using var input = process.StandardInput.BaseStream;
            await sendInput(input, ct).ConfigureAwait(false);
        }
    }

    internal static CancellationTokenRegistration StopOnCancellation(Process process, CancellationToken ct) =>
        ct.Register(() =>
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });

    // Called from the desktop thread so the macOS NSSound operations stay on the main thread.
    internal static async Task PlayAsync(byte[] wave, CancellationToken ct)
    {
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(40, 4));
        if (bytes <= 0 || bytes != wave.Length - 44) throw new InvalidDataException("The voice engine returned invalid audio.");

        await Playback.WaitAsync(ct);
        GCHandle memory = default;
        bool started = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
            {
                // SND_MEMORY | SND_ASYNC | SND_NODEFAULT. Keep the WAV pinned until playback stops.
                memory = GCHandle.Alloc(wave, GCHandleType.Pinned);
                started = PlaySound(memory.AddrOfPinnedObject(), IntPtr.Zero, 0x0007);
            }
            else if (OperatingSystem.IsMacOS())
                started = GlintPlayVoice(wave, wave.Length) != 0;
            if (!started) throw new IOException("Glint could not play the summary audio.");
            await Task.Delay(TimeSpan.FromSeconds(bytes / 48000d) + TimeSpan.FromMilliseconds(100), ct);
        }
        finally
        {
            if (started)
            {
                if (OperatingSystem.IsWindows()) PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
                else GlintStopVoice();
            }
            if (memory.IsAllocated) memory.Free();
            Playback.Release();
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);
    [DllImport("libGlintMac.dylib")]
    private static extern int GlintPlayVoice(byte[] wave, int length);
    [DllImport("libGlintMac.dylib")]
    private static extern void GlintStopVoice();
}
