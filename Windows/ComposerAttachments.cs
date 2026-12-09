using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Glint.Services;

namespace Glint.Windows;

internal sealed class ComposerAttachments
{
    private const int MaxAttachments = 4;
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private const int MaxTextBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly TextBox _input;
    private readonly Button _attach;
    private readonly WrapPanel _files;
    private readonly TextBlock _error;
    private readonly List<PromptAttachment> _attachments = [];
    private int _revision;
    private bool _busy;

    public event Action? Changed;
    public bool IsPickingFiles { get; private set; }

    public ComposerAttachments(TextBox input, Button attach, WrapPanel files, TextBlock error)
    {
        _input = input;
        _attach = attach;
        _files = files;
        _error = error;
        attach.Click += PickFiles;
        input.PastingFromClipboard += PasteImage;
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.IsReadOnlyProperty) UpdateButton();
        };
        files.DetachedFromVisualTree += (_, _) => Clear();
    }

    public PromptSubmission? GetSubmission(EffortMarker effort)
    {
        if (_busy || _input.IsReadOnly) return null;
        var text = effort.GetSubmission(_attachments.Count > 0 ? "Help me with these attachments." : null);
        if (text is null) return null;
        if (text.StartsWith('$') && _attachments.Count > 0)
        {
            SetError("Remove attachments before running a PowerShell command.");
            return null;
        }

        var submission = new PromptSubmission(text, _attachments.ToArray());
        Clear();
        return submission;
    }

    public void Clear()
    {
        _revision++;
        _attachments.Clear();
        _files.Children.Clear();
        _files.IsVisible = false;
        SetError(null);
    }

    private async void PickFiles(object? sender, RoutedEventArgs e)
    {
        if (_busy || _input.IsReadOnly || TopLevel.GetTopLevel(_input)?.StorageProvider is not { } storage)
            return;

        int revision = StartLoading();
        try
        {
            IsPickingFiles = true;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach images or text files",
                AllowMultiple = true,
            });
            IsPickingFiles = false;

            var errors = new List<string>();
            foreach (var file in files)
            {
                if (!IsCurrent(revision)) return;
                if (_attachments.Count >= MaxAttachments)
                {
                    errors.Add($"You can attach up to {MaxAttachments} files per message.");
                    break;
                }

                try
                {
                    var attachment = await ReadFileAsync(file);
                    if (IsCurrent(revision)) Add(attachment);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
                {
                    errors.Add(ex is DecoderFallbackException
                        ? $"{file.Name} is not valid UTF-8 text."
                        : $"Could not attach {file.Name}. {ex.Message}");
                }
            }

            if (IsCurrent(revision)) SetError(string.Join(" ", errors));
        }
        catch (Exception ex)
        {
            if (IsCurrent(revision)) SetError($"Could not open attachments. {ex.Message}");
        }
        finally
        {
            IsPickingFiles = false;
            FinishLoading();
            if (IsCurrent(revision)) _input.Focus();
        }
    }

    private async void PasteImage(object? sender, RoutedEventArgs e)
    {
        if (_busy || _input.IsReadOnly || TopLevel.GetTopLevel(_input)?.Clipboard is not { } clipboard)
            return;

        int revision = StartLoading();
        try
        {
            // TextBox still handles normal text paste, including selection and undo.
            if (!string.IsNullOrEmpty(await clipboard.TryGetTextAsync()) || !IsCurrent(revision)) return;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null || !IsCurrent(revision)) return;
            if (_attachments.Count >= MaxAttachments)
            {
                SetError($"You can attach up to {MaxAttachments} files per message.");
                return;
            }
            using var png = new MemoryStream();
            bitmap.Save(png);
            if (png.Length > MaxImageBytes)
            {
                SetError("Clipboard images must be 5 MB or smaller.");
                return;
            }

            Add(new PromptAttachment("Pasted image", Image: new ImageAttachment(png.ToArray(), "image/png")));
        }
        catch (Exception ex)
        {
            if (IsCurrent(revision)) SetError($"Could not attach the clipboard image. {ex.Message}");
        }
        finally
        {
            FinishLoading();
        }
    }

    private static async Task<PromptAttachment> ReadFileAsync(IStorageFile file)
    {
        string? mimeType = Path.GetExtension(file.Name).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => null,
        };

        int limit = mimeType is null ? MaxTextBytes : MaxImageBytes;
        await using var stream = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, limit + 1 - (int)buffer.Length)))) > 0)
        {
            if (buffer.Length + read > limit)
                throw new IOException(mimeType is null
                    ? "Use a UTF-8 text file up to 64 KB or a PNG, JPEG, WebP or GIF image."
                    : "Images must be 5 MB or smaller.");
            buffer.Write(chunk, 0, read);
        }

        byte[] bytes = buffer.ToArray();
        if (mimeType is not null)
        {
            if (!HasImageSignature(bytes, mimeType)) throw new IOException("The file does not match its image format.");
            return new PromptAttachment(file.Name, Image: new ImageAttachment(bytes, mimeType));
        }

        var text = Utf8.GetString(bytes).TrimStart('\uFEFF');
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new IOException("Choose a UTF-8 text file or a supported image.");
        return new PromptAttachment(file.Name, Text: text);
    }

    private static bool HasImageSignature(ReadOnlySpan<byte> bytes, string mimeType) => mimeType switch
    {
        "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8),
        "image/gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
        _ => false,
    };

    private int StartLoading()
    {
        _busy = true;
        UpdateButton();
        SetError(null);
        return _revision;
    }

    private bool IsCurrent(int revision) => revision == _revision && !_input.IsReadOnly;

    private void FinishLoading()
    {
        _busy = false;
        UpdateButton();
    }

    private void UpdateButton() => _attach.IsEnabled = !_busy && !_input.IsReadOnly;

    private void Add(PromptAttachment attachment)
    {
        _attachments.Add(attachment);
        var remove = new Button
        {
            Content = $"✕  {Strings.Excerpt(attachment.Name, 60)}",
            Classes = { "action" },
        };
        AutomationProperties.SetName(remove, $"Remove {attachment.Name}");
        ToolTip.SetTip(remove, attachment.Name);
        remove.Click += (_, _) =>
        {
            _attachments.Remove(attachment);
            _files.Children.Remove(remove);
            _files.IsVisible = _attachments.Count > 0;
            SetError(null);
            _input.Focus();
        };
        _files.Children.Add(remove);
        _files.IsVisible = true;
        Changed?.Invoke();
    }

    private void SetError(string? error)
    {
        _error.Text = error;
        _error.IsVisible = !string.IsNullOrWhiteSpace(error);
        Changed?.Invoke();
    }
}
