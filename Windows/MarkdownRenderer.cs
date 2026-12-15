using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Glint.Windows;

/// <summary>
/// Theme knobs so each window can render markdown to match its own look.
/// </summary>
public sealed record MarkdownStyle
{
    public required double FontSize { get; init; }
    public required IBrush Foreground { get; init; }
    public required IBrush CodeForeground { get; init; }
    public required IBrush CodeBackground { get; init; }
    public required IBrush LinkForeground { get; init; }
    public IBrush? Muted { get; init; }
    public IBrush? UserForeground { get; init; }
    public FontFamily Monospace { get; init; } = new("Cascadia Mono,Consolas,Menlo,monospace");

    public IBrush MutedOrForeground => Muted ?? Foreground;
    public IBrush UserOrForeground => UserForeground ?? Foreground;
}

/// <summary>
/// Small dependency-free markdown renderer: turns markdown into a tree of
/// Avalonia controls — paragraphs, headings, fenced code blocks, lists,
/// blockquotes, pipe tables and horizontal rules, plus inline bold/italic/
/// code/strikethrough/links. Built for Glint's dark windows; the summary card
/// and the session window share it so results look the same everywhere.
/// </summary>
public static class MarkdownRenderer
{
    private static readonly TextDecorationCollection Strike = new()
    {
        new TextDecoration { Location = TextDecorationLocation.Strikethrough },
    };

    private static readonly TextDecorationCollection Underline = new()
    {
        new TextDecoration { Location = TextDecorationLocation.Underline },
    };

    // ---- block-level patterns ----
    private static readonly Regex HeadingRx = new(
        @"^\s{0,3}(?<level>#{1,6})\s+(?<text>.*)$", RegexOptions.NonBacktracking);
    private static readonly Regex HrRx = new(
        @"^\s{0,3}(?:-{3,}|\*{3,}|_{3,})\s*$", RegexOptions.Compiled);
    private static readonly Regex ListRx = new(
        @"^(?<indent>[\t ]*)(?<marker>[-*+]|\d{1,9}[.)])(?<space>[\t ]+)(?<content>.*)$",
        RegexOptions.Compiled);
    private static readonly Regex TableDelimRx = new(
        @"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)+\|?\s*$", RegexOptions.NonBacktracking);

    // ---- inline patterns (order matters: code, bold before italic) ----
    private static readonly Regex InlineRx = new(
        @"(?<code>`[^`\n]+`)" +
        @"|(?<bold>\*\*(?!\s)[^\n]*?(?<!\s)\*\*)" +
        @"|(?<italic>\*(?![\s*])[^\n]*?(?<!\s)\*)" +
        @"|(?<strike>~~(?!\s)[^\n]*?(?<!\s)~~)" +
        @"|(?<link>\[(?<label>[^\[\]\n]+)\]\((?<url>[^()\s]+(?:\([^()\s]*\)[^()\s]*)*)\))" +
        @"|<(?<enclosed>https?://[^\s<>]+)>" +
        @"|(?<auto>https?://[^\s<>]+)",
        RegexOptions.Compiled);

    /// <summary>Renders markdown into a stack panel of block controls.</summary>
    public static StackPanel Render(string? markdown, MarkdownStyle style) => Render(markdown, style, 0);

    private static StackPanel Render(string? markdown, MarkdownStyle style, int quoteDepth)
    {
        var root = new StackPanel();
        if (string.IsNullOrWhiteSpace(markdown)) return root;

        var lines = markdown!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            if (FenceLength(line.AsSpan().TrimStart()) is >= 3)
            {
                int end = FindFenceEnd(lines, i);
                var code = string.Join("\n", lines[(i + 1)..end]);
                root.Children.Add(BuildCodeBlock(code, style));
                i = end + 1;
                continue;
            }

            var hm = HeadingRx.Match(line);
            if (hm.Success)
            {
                var heading = hm.Groups["text"].Value.TrimEnd();
                var title = heading.TrimEnd('#');
                if (title.Length > 0 && char.IsWhiteSpace(title[^1])) heading = title.TrimEnd();
                root.Children.Add(BuildHeading(hm.Groups["level"].Value.Length, heading, style));
                i++;
                continue;
            }

            if (HrRx.IsMatch(line))
            {
                root.Children.Add(BuildRule(style));
                i++;
                continue;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                var (quote, next) = CollectQuote(lines, i);
                root.Children.Add(BuildQuote(quote, style, quoteDepth));
                i = next;
                continue;
            }

            if (ListRx.IsMatch(line))
            {
                var (items, next) = CollectList(lines, i);
                root.Children.Add(BuildList(items, style));
                i = next;
                continue;
            }

            if (IsTableStart(lines, i))
            {
                var (rows, next) = CollectTable(lines, i);
                // One unusually wide row must not multiply every other row into
                // thousands of empty controls. Keep the original text selectable.
                root.Children.Add((long)rows.Count * rows.Max(row => row.Length) > 1024
                    ? BuildCodeBlock(string.Join("\n", lines[i..next]), style)
                    : BuildTable(rows, style));
                i = next;
                continue;
            }

            // Paragraph: gather until a blank line or the start of another block.
            // A paragraph opened with ❯ is the user's prompt, not the agent's.
            int start = i;
            var paraStyle = line.TrimStart().StartsWith('❯')
                ? style with { Foreground = style.UserOrForeground }
                : style;
            var para = new StringBuilder();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && !StartsBlock(lines, i))
            {
                if (para.Length > 0) para.Append('\n');
                para.Append(lines[i].Trim());
                i++;
            }
            if (para.Length == 0) // safety: never stall on a line we can't place
            {
                para.Append(line.Trim());
                i = start + 1;
            }
            root.Children.Add(BuildParagraph(para.ToString(), paraStyle));
        }

        return root;
    }

    internal static StackPanel RenderReply(string text, MarkdownStyle style)
    {
        var root = Render(text, style);
        foreach (var block in root.GetVisualDescendants().OfType<MarkdownTextBlock>())
            block.IsAssistantReply = true;
        return root;
    }

    // ---- block detection / collection ----

    private static bool StartsBlock(string[] lines, int i)
    {
        var line = lines[i];
        return FenceLength(line.AsSpan().TrimStart()) >= 3 || HeadingRx.IsMatch(line) || HrRx.IsMatch(line) ||
               line.TrimStart().StartsWith('>') || ListRx.IsMatch(line) || IsTableStart(lines, i);
    }

    internal static string LiteralBlock(string text)
    {
        int length = 3;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.AsSpan().TrimStart();
            if (!trimmed.IsEmpty && trimmed[0] == '`')
                length = Math.Max(length, FenceLength(trimmed) + 1);
        }
        var fence = new string('`', length);
        return $"{fence}\n{text}\n{fence}";
    }

    private static int FenceLength(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[0] is not ('`' or '~')) return 0;
        int length = 1;
        while (length < line.Length && line[length] == line[0]) length++;
        return length;
    }

    internal static int FindFenceEnd(string[] lines, int start)
    {
        var opening = lines[start].AsSpan().TrimStart();
        int minimumLength = FenceLength(opening);
        if (minimumLength < 3) return lines.Length;

        for (int i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i].AsSpan().Trim();
            if (line.Length >= minimumLength && line[0] == opening[0] && FenceLength(line) == line.Length)
                return i;
        }
        return lines.Length;
    }

    private static (string Text, int Next) CollectQuote(string[] lines, int start)
    {
        var sb = new StringBuilder();
        int i = start;
        while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
        {
            var content = lines[i].TrimStart()[1..]; // drop '>'
            if (content.StartsWith(' ')) content = content[1..];
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(content);
            i++;
        }
        return (sb.ToString(), i);
    }

    private sealed record Item(int Indent, string Marker, string Content);

    private static (List<Item> Items, int Next) CollectList(string[] lines, int start)
    {
        var items = new List<Item>();
        int i = start;
        while (i < lines.Length)
        {
            var m = ListRx.Match(lines[i]);
            if (m.Success)
            {
                var markerRaw = m.Groups["marker"].Value;
                bool ordered = char.IsDigit(markerRaw[0]);
                items.Add(new Item(
                    NormalizeIndent(m.Groups["indent"].Value),
                    ordered ? markerRaw : "•",
                    m.Groups["content"].Value.Trim()));
                i++;
            }
            else if (items.Count > 0 && !string.IsNullOrWhiteSpace(lines[i]) &&
                     IsIndented(lines[i]) && !StartsBlock(lines, i))
            {
                // wrapped continuation of the previous item
                var last = items[^1];
                items[^1] = last with { Content = (last.Content + " " + lines[i].Trim()).Trim() };
                i++;
            }
            else
            {
                break;
            }
        }
        return (items, i);
    }

    private static int NormalizeIndent(string indent)
    {
        int spaces = 0;
        foreach (var c in indent) spaces += c == '\t' ? 2 : 1;
        return spaces / 2;
    }

    private static bool IsIndented(string line) => line.Length > 0 && (line[0] == ' ' || line[0] == '\t');

    private static bool IsTableStart(string[] lines, int i) =>
        i + 1 < lines.Length &&
        lines[i].Contains('|') &&
        !string.IsNullOrWhiteSpace(lines[i]) &&
        TableDelimRx.IsMatch(lines[i + 1]);

    private static (List<string[]> Rows, int Next) CollectTable(string[] lines, int start)
    {
        var rows = new List<string[]> { SplitCells(lines[start]) };
        int i = start + 2; // header + delimiter
        while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
        {
            rows.Add(SplitCells(lines[i]));
            i++;
        }
        return (rows, i);
    }

    private static string[] SplitCells(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith("|")) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToArray();
    }

    // ---- block builders ----

    private static MarkdownTextBlock NewText(MarkdownStyle style, double sizeFactor = 1.0) => new()
    {
        FontSize = style.FontSize * sizeFactor,
        Foreground = style.Foreground,
        TextWrapping = TextWrapping.Wrap,
    };

    private static Control BuildParagraph(string text, MarkdownStyle style)
    {
        var tb = NewText(style);
        AppendInlines(tb, text, style);
        tb.Margin = new Thickness(0, 0, 0, style.FontSize * 0.6);
        return tb;
    }

    private static Control BuildHeading(int level, string text, MarkdownStyle style)
    {
        double factor = level switch { 1 => 1.5, 2 => 1.3, 3 => 1.15, _ => 1.05 };
        var tb = NewText(style, factor);
        tb.FontWeight = FontWeight.Bold;
        AppendInlines(tb, text, style);
        tb.Margin = new Thickness(0, style.FontSize * 0.7, 0, style.FontSize * 0.35);
        return tb;
    }

    private static Control BuildCodeBlock(string code, MarkdownStyle style)
    {
        var tb = NewText(style, 0.92);
        tb.FontFamily = style.Monospace;
        tb.Text = code;
        return new Border
        {
            Background = style.CodeBackground,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 9),
            Margin = new Thickness(0, style.FontSize * 0.4, 0, style.FontSize * 0.6),
            Child = tb,
        };
    }

    private static Control BuildQuote(string text, MarkdownStyle style, int depth)
    {
        var muted = style with { Foreground = style.MutedOrForeground };
        return new Border
        {
            Padding = new Thickness(15, 2, 12, 2),
            Margin = new Thickness(0, style.FontSize * 0.3, 0, style.FontSize * 0.6),
            BorderBrush = style.MutedOrForeground,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Child = depth < 6 ? Render(text, muted, depth + 1) : BuildParagraph(text, muted),
        };
    }

    private static Control BuildRule(MarkdownStyle style) => new Border
    {
        Height = 1,
        Background = style.MutedOrForeground,
        Opacity = 0.35,
        Margin = new Thickness(0, style.FontSize * 0.5, 0, style.FontSize * 0.6),
    };

    private static Control BuildList(List<Item> items, MarkdownStyle style)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, style.FontSize * 0.6) };
        foreach (var item in items)
        {
            var columns = new ColumnDefinitions
            {
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            };
            var row = new Grid { ColumnDefinitions = columns, ColumnSpacing = 8 };

            var marker = NewText(style);
            marker.Text = item.Marker;
            if (panel.Children.Count > 0) marker.CopySeparator = "\n";
            marker.Foreground = style.LinkForeground;
            marker.FontWeight = FontWeight.SemiBold;
            Grid.SetColumn(marker, 0);

            var content = NewText(style);
            content.CopySeparator = " ";
            AppendInlines(content, item.Content, style);
            Grid.SetColumn(content, 1);

            row.Children.Add(marker);
            row.Children.Add(content);
            row.Margin = new Thickness(item.Indent * style.FontSize * 1.1, 0, 0, style.FontSize * 0.3);
            panel.Children.Add(row);
        }
        return panel;
    }

    private static Control BuildTable(List<string[]> rows, MarkdownStyle style)
    {
        if (rows.Count == 0) return new StackPanel();
        int cols = rows.Max(r => r.Length);
        if (cols == 0) return new StackPanel();

        var grid = new Grid
        {
            RowDefinitions = MakeRows(rows.Count + 1), // header + separator + body
            ColumnDefinitions = MakeStarColumns(cols),
            Margin = new Thickness(0, style.FontSize * 0.3, 0, style.FontSize * 0.6),
        };

        int row = 0;
        for (int c = 0; c < cols; c++)
        {
            var cell = NewText(style);
            if (c > 0) cell.CopySeparator = "\t";
            cell.FontWeight = FontWeight.SemiBold;
            cell.Margin = new Thickness(6, 3);
            AppendInlines(cell, c < rows[0].Length ? rows[0][c] : "", style);
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }
        row++;

        var sep = new Border
        {
            Height = 1,
            Background = style.MutedOrForeground,
            Opacity = 0.35,
            Margin = new Thickness(0, 2),
        };
        Grid.SetRow(sep, row);
        Grid.SetColumn(sep, 0);
        Grid.SetColumnSpan(sep, cols);
        grid.Children.Add(sep);
        row++;

        for (int r = 1; r < rows.Count; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var cell = NewText(style);
                cell.CopySeparator = c == 0 ? "\n" : "\t";
                cell.Margin = new Thickness(6, 3);
                AppendInlines(cell, c < rows[r].Length ? rows[r][c] : "", style);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
            row++;
        }
        return grid;
    }

    private static RowDefinitions MakeRows(int n)
    {
        var rd = new RowDefinitions();
        for (int i = 0; i < n; i++) rd.Add(new RowDefinition { Height = GridLength.Auto });
        return rd;
    }

    private static ColumnDefinitions MakeStarColumns(int n)
    {
        var cd = new ColumnDefinitions();
        for (int i = 0; i < n; i++) cd.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return cd;
    }

    // ---- inline rendering ----

    private static void AppendInlines(MarkdownTextBlock tb, string text, MarkdownStyle style)
    {
        if (string.IsNullOrEmpty(text)) return;

        // Inlines is created lazily by TextBlock and is never null in practice.
        var inlines = tb.Inlines!;

        int pos = 0;
        foreach (Match m in InlineRx.Matches(text))
        {
            if (m.Index > pos)
                inlines.Add(new Run(text[pos..m.Index]));
            pos = m.Index + m.Length;

            if (m.Groups["code"].Success)
                inlines.Add(new Run(m.Value[1..^1])
                    { FontFamily = style.Monospace, Foreground = style.CodeForeground });
            else if (m.Groups["bold"].Success)
                inlines.Add(new Run(m.Value[2..^2]) { FontWeight = FontWeight.Bold });
            else if (m.Groups["italic"].Success)
                inlines.Add(new Run(m.Value[1..^1]) { FontStyle = FontStyle.Italic });
            else if (m.Groups["strike"].Success)
                inlines.Add(new Run(m.Value[2..^2]) { TextDecorations = Strike });
            else if (m.Groups["link"].Success)
                tb.AddLink(m.Groups["label"].Value, m.Groups["url"].Value, style.LinkForeground);
            else if (m.Groups["enclosed"].Success)
            {
                var url = m.Groups["enclosed"].Value;
                tb.AddLink(url, url, style.LinkForeground);
            }
            else if (m.Groups["auto"].Success)
            {
                var url = TrimBareUrl(m.Value);
                tb.AddLink(url, url, style.LinkForeground);
                if (url.Length < m.Length) inlines.Add(new Run(m.Value[url.Length..]));
            }
        }
        if (pos < text.Length)
            inlines.Add(new Run(text[pos..]));
    }

    private static string TrimBareUrl(string url)
    {
        var excessClosingParens = url.Count(c => c == ')') - url.Count(c => c == '(');
        var end = url.Length;
        while (end > 0)
        {
            var last = url[end - 1];
            if (last == ')' && excessClosingParens > 0) excessClosingParens--;
            else if (!".,;:!?".Contains(last)) break;
            end--;
        }
        return url[..end];
    }

    // Keep links as text runs so they wrap and remain part of the selection.
    internal sealed class MarkdownTextBlock : CopyableTextBlock
    {
        private static readonly Cursor LinkCursor = new(StandardCursorType.Hand);
        private readonly Dictionary<Run, Uri> _links = new();
        private Uri? _pressedLink;

        internal bool IsAssistantReply { get; set; }
        internal string CopySeparator { get; set; } = "\n\n";
        internal string PlainText => Inlines is { Count: > 0 } inlines ? inlines.Text ?? "" : Text ?? "";

        internal void AddLink(string label, string destination, IBrush foreground)
        {
            var run = new Run(label);
            Inlines!.Add(run);
            if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https" or "mailto")) return;

            run.Foreground = foreground;
            run.TextDecorations = Underline;
            if (_links.Count == 0)
            {
                PointerMoved += (_, e) =>
                {
                    if (GetLink(e.GetPosition(this)) is null) ClearValue(CursorProperty);
                    else Cursor = LinkCursor;
                };
                PointerExited += (_, _) => ClearValue(CursorProperty);
                AddHandler(PointerPressedEvent, (_, e) =>
                {
                    // Selection can invalidate the layout before the tap is raised.
                    var point = e.GetCurrentPoint(this);
                    _pressedLink = point.Properties.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                        ? GetLink(point.Position) : null;
                }, RoutingStrategies.Tunnel);
                Tapped += OnLinkTapped;
            }
            _links.Add(run, uri);
        }

        private Uri? GetLink(Point point)
        {
            var layout = GetTextLayoutForHitTest();
            var start = 0;
            foreach (var run in Inlines!.OfType<Run>())
            {
                var length = run.Text?.Length ?? 0;
                if (_links.TryGetValue(run, out var uri) &&
                    layout.HitTestTextRange(start, length).Any(rect => rect.Contains(point)))
                    return uri;
                start += length;
            }
            return null;
        }

        private async void OnLinkTapped(object? sender, TappedEventArgs e)
        {
            var uri = _pressedLink;
            _pressedLink = null;
            if (uri is null) return;

            e.Handled = true;
            if (SelectionStart != SelectionEnd || GetLink(e.GetPosition(this)) != uri ||
                TopLevel.GetTopLevel(this) is not { } topLevel) return;
            try { await topLevel.Launcher.LaunchUriAsync(uri); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        }
    }
}
