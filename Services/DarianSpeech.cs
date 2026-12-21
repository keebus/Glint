using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Glint.Services;

internal static class DarianSpeech
{
    private const string Revision = "757bff9493bce7b95f9e99ead1dc57ad47288d60";
    private const int PronunciationOffset = 11;
    private const int DictionaryOffset = 23525;
    private static readonly Asset Pico = new("pico.bin", 49922,
        "D9F06D5C37E0B8A1BC1DACFE5F62C8949AD66FCA388710D60D24426C76406010");
    private static readonly Asset Nano = new("nano.bin", 98761,
        "116518F54D448C164A84DA66468D1744B652030A0F0EC398E00A0CF244FBCD68");
    private static readonly Asset Clear = new("clear.bin", 503368,
        "F12622E6630ED274D2335466E6F18682593F07833C983311D58351FA5763AD5E");
    private static readonly Asset CompactLexicon = new("compact.lex", 81592,
        "6049518D54A3FF11AA325F4DE8F7FD65660894C2CD4B83CE16FD097C44A16501");
    private static readonly Asset EnglishLexicon = new("english.lex", 368502,
        "CFCB2F1F6C81651951A9D9C5CD8AD31D0DA0E14FBEFF2A8F30CFE6C135031D52");
    private static readonly Lazy<HttpClient> Http = new(() => new HttpClient());

    internal static async Task<byte[]> SynthesizeAsync(string text, VoiceModel voice, int ratePercent, CancellationToken ct)
    {
        var (helper, weights, lexicon, modelOffset) = voice switch
        {
            VoiceModel.DarianPico => ("Glint.Darian", Pico, CompactLexicon, 1334),
            VoiceModel.DarianNano => ("Glint.Darian.Nano", Nano, EnglishLexicon, 1335),
            VoiceModel.DarianClear => ("Glint.Darian.Clear", Clear, EnglishLexicon, 1388),
            _ => throw new ArgumentOutOfRangeException(nameof(voice)),
        };
        var start = new ProcessStartInfo(SummarySpeech.EnginePath(helper));
        start.ArgumentList.Add((ratePercent / 100m).ToString(CultureInfo.InvariantCulture));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var model = await LoadAsync(weights, timeout.Token).ConfigureAwait(false);
            var pronunciation = await LoadAsync(lexicon, timeout.Token).ConfigureAwait(false);
            return await SummarySpeech.RunEngineAsync(start,
                (input, token) => SendInputAsync(input, model.AsMemory(modelOffset), pronunciation, text, token),
                "Darian", timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Darian speech generation timed out.");
        }
    }

    private static async Task SendInputAsync(Stream input, ReadOnlyMemory<byte> model, byte[] pronunciation, string text,
        CancellationToken ct)
    {
        await input.WriteAsync(pronunciation.AsMemory(PronunciationOffset,
            DictionaryOffset - PronunciationOffset), ct).ConfigureAwait(false);
        await input.WriteAsync(model, ct).ConfigureAwait(false);
        using var compressed = new MemoryStream(pronunciation, DictionaryOffset, pronunciation.Length - DictionaryOffset);
        using var dictionary = new ZLibStream(compressed, CompressionMode.Decompress);
        await dictionary.CopyToAsync(input, ct).ConfigureAwait(false);
        await input.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> LoadAsync(Asset asset, CancellationToken ct)
    {
        var directory = Path.Combine(BuiltinTools.DataDirectory, "voice", "darian-" + Revision[..12]);
        var path = Path.Combine(directory, asset.Name);
        try
        {
            using var file = File.OpenRead(path);
            if (await ReadVerifiedAsync(file, asset, ct).ConfigureAwait(false) is { } cached) return cached;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        var url = $"https://raw.githubusercontent.com/AustinAWay/Darian-Voice/{Revision}/darian/weights/{asset.Name}";
        using var response = await Http.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var download = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = await ReadVerifiedAsync(download, asset, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException($"The downloaded Darian file failed verification ({asset.Name}).");

        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return bytes;
    }

    private static async Task<byte[]?> ReadVerifiedAsync(Stream stream, Asset asset, CancellationToken ct)
    {
        var buffer = new byte[asset.Size + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct)
            .ConfigureAwait(false);
        if (length != asset.Size || Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, length))) != asset.Hash)
            return null;
        return buffer[..length];
    }

    private sealed record Asset(string Name, int Size, string Hash);
}
