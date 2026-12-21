using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Glint.Services;

namespace Glint.Windows;

internal partial class SettingsWindow
{
    private CancellationTokenSource? _googleOperation;

    private async void OnConnectGmail(object? sender, RoutedEventArgs e)
    {
        await RunGoogleOperationAsync(connecting: true, async ct =>
        {
            GoogleOAuthClient? client = null;
            if (!GoogleAccount.IsConnected && !GoogleOAuthClient.HasBundledClient)
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select Google Desktop OAuth client JSON",
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }],
                });
                if (files.Count == 0) return null;
                ct.ThrowIfCancellationRequested();
                await using var stream = await files[0].OpenReadAsync();
                client = await GoogleOAuthClient.ImportAsync(stream, ct);
            }
            GoogleStatus.Text = "Finish signing in and approve Gmail access in your browser.";
            var email = await GoogleAccount.Default.ConnectGmailAsync(client, uri => Launcher.LaunchUriAsync(uri), ct);
            return $"Connected as {email}.";
        });
    }

    private async void OnDisconnectGmail(object? sender, RoutedEventArgs e)
    {
        await RunGoogleOperationAsync(connecting: false, async ct =>
        {
            GoogleStatus.Text = "Revoking Gmail access…";
            await GoogleAccount.Default.DisconnectAsync(ct);
            return "Gmail disconnected.";
        });
    }

    private void OnCancelGoogleSignIn(object? sender, RoutedEventArgs e) => _googleOperation?.Cancel();

    private async void OnGoogleSetupGuide(object? sender, RoutedEventArgs e)
    {
        if (!await Launcher.LaunchUriAsync(new Uri("https://support.google.com/cloud/answer/15544987")))
            GoogleStatus.Text = "Could not open the Gmail API setup guide.";
    }

    private async Task RunGoogleOperationAsync(bool connecting, Func<CancellationToken, Task<string?>> run)
    {
        if (_googleOperation is not null) return;
        using var operation = new CancellationTokenSource();
        _googleOperation = operation;
        RefreshGoogleConnection(connecting: connecting);
        string? status = null;
        try { status = await run(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { status = "Google operation canceled."; }
        catch (OperationCanceledException) { status = "Google did not respond in time. Try again."; }
        catch (JsonException) { status = "Could not read the OAuth client file or Google's response."; }
        catch (Exception ex) when (ModelSettings.IsReadError(ex) || ex is HttpRequestException or SocketException
                                   or InvalidOperationException or TimeoutException)
        {
            status = ex.Message;
        }
        finally
        {
            _googleOperation = null;
            RefreshGoogleConnection(status);
        }
    }

    private void RefreshGoogleConnection(string? status = null, bool connecting = false)
    {
        bool connected = GoogleAccount.IsConnected;
        bool needsClient = !connected && !GoogleOAuthClient.HasBundledClient;
        GoogleSetupInstructions.IsVisible = needsClient;
        GoogleSetupGuideButton.IsVisible = needsClient;
        GoogleConnectButton.Content = connected ? "Reconnect Gmail" : needsClient ? "Import OAuth client" : "Connect Gmail";
        GoogleConnectButton.IsEnabled = _googleOperation is null;
        GoogleDisconnectButton.IsVisible = connected;
        GoogleDisconnectButton.IsEnabled = _googleOperation is null;
        GoogleCancelButton.IsVisible = _googleOperation is not null && connecting;
        GoogleStatus.Text = status ?? (connected ? "Gmail access is configured." : "Gmail is disconnected.");
    }
}
