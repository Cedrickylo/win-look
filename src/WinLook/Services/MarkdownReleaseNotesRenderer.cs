using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace WinLook.Services;

/// <summary>
/// Renders GitHub Release Markdown into native WinUI 3 XAML typography (zero WebView2 overhead).
/// Supports headings, bullet lists, inline bold/code/links, and fenced code blocks.
/// </summary>
public static class MarkdownReleaseNotesRenderer
{
    private static readonly FontFamily UiFont = new("Segoe UI Variable");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    public static void RenderInto(Panel container, string markdown)
    {
        container.Children.Clear();

        if (string.IsNullOrWhiteSpace(markdown))
        {
            container.Children.Add(new TextBlock
            {
                Text = "No release notes were provided for this release.",
                FontFamily = UiFont,
                FontSize = 13,
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        string cleaned = StripAutomatedReleaseFooter(markdown);
        string[] lines = cleaned.Replace("\r\n", "\n").Split('\n');

        bool inCodeFence = false;
        var codeLines = new List<string>();
        bool firstElement = true;

        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i];
            string trimmed = raw.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inCodeFence)
                {
                    AddCodeBlock(container, string.Join('\n', codeLines), firstElement);
                    codeLines.Clear();
                    inCodeFence = false;
                    firstElement = false;
                }
                else
                {
                    inCodeFence = true;
                    codeLines.Clear();
                }
                continue;
            }

            if (inCodeFence)
            {
                codeLines.Add(raw);
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (trimmed.StartsWith("#### ", StringComparison.Ordinal))
            {
                AddHeading(container, trimmed[5..].Trim(), fontSize: 13.5, topMargin: firstElement ? 0 : 10);
                firstElement = false;
            }
            else if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                AddHeading(container, trimmed[4..].Trim(), fontSize: 14.5, topMargin: firstElement ? 0 : 12);
                firstElement = false;
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                AddHeading(container, trimmed[3..].Trim(), fontSize: 16, topMargin: firstElement ? 0 : 14);
                firstElement = false;
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                AddHeading(container, trimmed[2..].Trim(), fontSize: 17, topMargin: firstElement ? 0 : 14);
                firstElement = false;
            }
            else if (IsBulletLine(raw, out int indentSpaces, out string bulletText))
            {
                AddBulletItem(container, bulletText, indentSpaces >= 2);
                firstElement = false;
            }
            else if (trimmed is "---" or "***" or "___")
            {
                container.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 8, 0, 8),
                    Opacity = 0.25,
                    Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
                });
                firstElement = false;
            }
            else
            {
                AddParagraph(container, trimmed, topMargin: firstElement ? 0 : 4);
                firstElement = false;
            }
        }

        if (inCodeFence && codeLines.Count > 0)
        {
            AddCodeBlock(container, string.Join('\n', codeLines), firstElement);
        }
    }

    private static string StripAutomatedReleaseFooter(string markdown)
    {
        // release.yml appends "### Downloads" and "### SHA-256 Checksums" at the bottom;
        // UpdateWindow already surfaces download controls and verifies SHA-256 automatically.
        int downloadsIdx = markdown.IndexOf("\n### Downloads", StringComparison.OrdinalIgnoreCase);
        if (downloadsIdx < 0 && markdown.StartsWith("### Downloads", StringComparison.OrdinalIgnoreCase))
        {
            downloadsIdx = 0;
        }

        if (downloadsIdx > 0)
        {
            return markdown[..downloadsIdx].TrimEnd();
        }

        return markdown.Trim();
    }

    private static bool IsBulletLine(string rawLine, out int leadingSpaces, out string text)
    {
        leadingSpaces = 0;
        while (leadingSpaces < rawLine.Length && rawLine[leadingSpaces] == ' ')
        {
            leadingSpaces++;
        }

        string rest = rawLine[leadingSpaces..];
        if (rest.StartsWith("- ", StringComparison.Ordinal) || rest.StartsWith("* ", StringComparison.Ordinal))
        {
            text = rest[2..].Trim();
            return true;
        }

        text = string.Empty;
        return false;
    }

    private static void AddHeading(Panel container, string text, double fontSize, double topMargin)
    {
        container.Children.Add(new TextBlock
        {
            Text = text,
            FontFamily = UiFont,
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, topMargin, 0, 4),
        });
    }

    private static void AddParagraph(Panel container, string text, double topMargin)
    {
        var rtb = CreateRichTextBlock(text);
        rtb.Margin = new Thickness(0, topMargin, 0, 4);
        container.Children.Add(rtb);
    }

    private static void AddBulletItem(Panel container, string text, bool nested)
    {
        var grid = new Grid
        {
            Margin = new Thickness(nested ? 18 : 2, 2, 0, 3),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new TextBlock
        {
            Text = nested ? "◦" : "•",
            FontFamily = UiFont,
            FontSize = 13,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        var rtb = CreateRichTextBlock(text);
        Grid.SetColumn(rtb, 1);
        grid.Children.Add(rtb);

        container.Children.Add(grid);
    }

    private static void AddCodeBlock(Panel container, string code, bool first)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, first ? 0 : 6, 0, 6),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Child = new TextBlock
            {
                Text = code,
                FontFamily = MonoFont,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
        };
        container.Children.Add(border);
    }

    private static RichTextBlock CreateRichTextBlock(string markdownLine)
    {
        var rtb = new RichTextBlock
        {
            FontFamily = UiFont,
            FontSize = 13,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };

        var paragraph = new Paragraph();
        AppendFormattedInlines(paragraph.Inlines, markdownLine);
        rtb.Blocks.Add(paragraph);
        return rtb;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            // Bold: **text**
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    var bold = new Bold();
                    AppendFormattedInlines(bold.Inlines, text[(i + 2)..end]);
                    inlines.Add(bold);
                    i = end + 2;
                    continue;
                }
            }

            // Inline code: `code`
            if (text[i] == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    inlines.Add(new Run
                    {
                        Text = text[(i + 1)..end],
                        FontFamily = MonoFont,
                        FontSize = 12,
                    });
                    i = end + 1;
                    continue;
                }
            }

            // Markdown link: [label](https://...)
            if (text[i] == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        string label = text[(i + 1)..closeBracket];
                        string url = text[(closeBracket + 2)..closeParen].Trim();
                        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                        {
                            var link = new Hyperlink();
                            link.Inlines.Add(new Run { Text = label });
                            link.Click += (_, _) => _ = Launcher.LaunchUriAsync(uri);
                            inlines.Add(link);
                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // Plain text run up to next special token.
            int next = i + 1;
            while (next < text.Length && text[next] is not ('*' or '`' or '['))
            {
                next++;
            }

            inlines.Add(new Run { Text = text[i..next] });
            i = next;
        }
    }
}
