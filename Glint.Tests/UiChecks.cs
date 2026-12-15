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
