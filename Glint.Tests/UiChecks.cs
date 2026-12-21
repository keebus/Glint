using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Glint.Services;
using Glint.Windows;
using SkiaSharp;

internal static class UiChecks
{
    // Must run before the console program's first await, on the desktop thread.
    internal static void Run(Action<bool, string> check)
    {
        AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
        GlintTheme.Register(Application.Current!);
        using var bitmap = new SKBitmap(320, 240);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            ComputerUseFrame.PaintFrame(canvas, 320, 240, 12, 24);
        }
        check(bitmap.GetPixel(160, 6).Alpha == 235 && bitmap.GetPixel(160, 120).Alpha == 0 &&
            bitmap.GetPixel(0, 0).Alpha == 0, "frame has a transparent center and rounded corners");
        if (OperatingSystem.IsWindows() && Environment.GetCommandLineArgs().Contains("--overlay"))
        {
            var frame = new ComputerUseFrame();
            try
            {
                check(frame.Show() && frame.Show(), "native desktop frame opens and reuses its window");
                frame.Hide();
                check(frame.Show(), "native desktop frame opens again after disposal");
            }
            finally { frame.Hide(); }
        }
        var settings = new SettingsWindow(ModelSettings.FilePath, new PromptTimers());
        check(settings.FindControl<Button>("FindModelsButton") != null, "provider discovery control loads");
        var navigation = settings.FindControl<ListBox>("Navigation")!;
        navigation.SelectedItem = settings.FindControl<ListBoxItem>("VoiceNav");
        check(settings.FindControl<StackPanel>("VoicePanel")!.IsVisible &&
            settings.FindControl<CheckBox>("VoiceEnabled")!.IsChecked == false &&
            settings.FindControl<NumericUpDown>("VoiceRate")!.Value == 100 &&
            settings.FindControl<ComboBox>("VoiceModelBox") is { ItemCount: 4, SelectedIndex: 0 } &&
            !Directory.Exists(Path.Combine(BuiltinTools.DataDirectory, "voice")),
            "voice settings default to off without loading assets");
        check(RunView.SpeechText("**Ready**. Open the [report](https://example.com/report).") ==
            "Ready. Open the report.", "speech takes the displayed text from markdown");
        settings.FindControl<ListBox>("Navigation")!.SelectedItem = settings.FindControl<ListBoxItem>("ToolsNav");
        var toolsPanel = settings.FindControl<StackPanel>("ToolsPanel")!;
        var gmailPanel = settings.FindControl<Border>("GoogleServicesPanel")!;
        var connectGmail = settings.FindControl<Button>("GoogleConnectButton")!;
        bool bundled = GoogleOAuthClient.HasBundledClient;
        check(toolsPanel.IsVisible && toolsPanel.Children.LastOrDefault() == gmailPanel &&
            connectGmail.IsEnabled && (string?)connectGmail.Content == (bundled ? "Connect Gmail" : "Import OAuth client") &&
            settings.FindControl<Button>("GoogleSetupGuideButton")!.IsVisible != bundled &&
            !settings.FindControl<Button>("GoogleDisconnectButton")!.IsVisible, "Google connection controls appear at the bottom of Tools");
        var view = new ConversationView();
        view.ShowPendingMessages(true, true, [], []);
        check(view.FindControl<Button>("StopButton")!.IsVisible, "stop available during a run");
        var activity = new RunActivity();
        view.BeginRun("hello", activity, "Thinking…");
        view.AppendStream("test");
        view.UpdateTranscript("hello", [new("hello", "# C#\n\nanswer", new TurnStats(5, TimeSpan.FromSeconds(1)), activity)]);
        view.EndRun();
        view.ShowPendingMessages(false, false, [], []);
        var body = view.FindControl<StackPanel>("TranscriptBody")!;
        check(!view.FindControl<Button>("StopButton")!.IsVisible &&
            body.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "Copy reply"),
            "completed run offers reply copy and hides stop");
        check(body.GetVisualDescendants().OfType<MarkdownRenderer.MarkdownTextBlock>().Any(b => b.PlainText == "C#"),
            "heading preserves literal hash");
        var quote = MarkdownRenderer.Render(new string('>', 16000) + " end", SessionText.Transcript);
        check(quote.GetVisualDescendants().OfType<Border>().Count() <= 7, "deep quotes render with bounded nesting");
        var table = MarkdownRenderer.Render("a | b\n---|---\n" + new string('|', 10000), SessionText.Transcript);
        check(table.GetVisualDescendants().Count() < 10, "extreme table stays readable without thousands of controls");
        var session = new SessionWindow();
        session.Close();
        settings.Close();
        Console.WriteLine("Desktop checks passed.");
    }
}
