using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectBunny.App.Services;

/// <summary>
/// Lightweight, zero-dependency Markdown-to-WPF <see cref="FlowDocument"/> renderer tailored for
/// GitHub Release notes (headings, blockquotes, fenced code blocks, nested lists, tables,
/// horizontal rules, bold/italic/strikethrough/inline code, and clickable hyperlinks).
/// </summary>
public static class MarkdownFlowDocumentBuilder
{
    private const string RepoBlobBaseUrl = "https://github.com/lsCoding666/ProjectBunny-ModManager/blob/main/";

    private static readonly Regex HeadingRegex = new(@"^(#{1,6})\s+(.+?)\s*#*$", RegexOptions.Compiled);
    private static readonly Regex HrRegex = new(@"^(?:[-*_]\s*){3,}$", RegexOptions.Compiled);
    private static readonly Regex UnorderedListRegex = new(@"^(\s*)[-*+]\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex OrderedListRegex = new(@"^(\s*)\d+[.)]\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex TableSepRegex = new(@"^\|?(?:\s*:?-{2,}:?\s*\|)+\s*:?-{2,}:?\s*\|?$", RegexOptions.Compiled);

    private static readonly Regex InlineTokenRegex = new(
        @"`([^`]+)`" +
        @"|\[([^\]]+)\]\(([^)\s]+)\)" +
        @"|\*\*\*(.+?)\*\*\*" +
        @"|\*\*(.+?)\*\*" +
        @"|~~(.+?)~~" +
        @"|(?<!\*)\*(?!\s)([^*]+?)(?<!\s)\*(?!\*)",
        RegexOptions.Compiled);

    public static FlowDocument Build(string markdown, Action<string> onLinkClick, FrameworkElement? themeHost = null)
    {
        var primaryBrush = ResolveBrush(themeHost, "TextFillColorPrimaryBrush", Brushes.White);
        var secondaryBrush = ResolveBrush(themeHost, "TextFillColorSecondaryBrush", new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC2)));
        var accentBrush = ResolveBrush(themeHost, "AccentTextFillColorPrimaryBrush", new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)));
        var borderBrush = ResolveBrush(themeHost, "ControlStrokeColorDefaultBrush", new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
        var codeBgBrush = new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x90, 0xA8));
        var quoteBgBrush = new SolidColorBrush(Color.FromArgb(0x18, 0x60, 0xCD, 0xFF));
        var tableHeaderBgBrush = new SolidColorBrush(Color.FromArgb(0x24, 0x80, 0x90, 0xA8));
        var monoFont = new FontFamily("Consolas, Cascadia Code, Courier New");

        var doc = new FlowDocument
        {
            PagePadding = new Thickness(4, 2, 10, 8),
            FontFamily = themeHost is Control c ? c.FontFamily : new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 13.5,
            Foreground = primaryBrush,
            TextAlignment = TextAlignment.Left
        };

        var lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;

        while (i < lines.Length)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // 1. Fenced code block (``` ... ```)
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                i++;
                var codeSb = new StringBuilder();
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    if (codeSb.Length > 0) codeSb.AppendLine();
                    codeSb.Append(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // consume closing ```

                var codePara = new Paragraph(new Run(codeSb.ToString()))
                {
                    FontFamily = monoFont,
                    FontSize = 12.2,
                    Foreground = primaryBrush,
                    Background = codeBgBrush,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 6, 0, 10)
                };
                doc.Blocks.Add(codePara);
                continue;
            }

            // 2. Horizontal rule (--- / ***)
            if (HrRegex.IsMatch(trimmed))
            {
                var sep = new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = borderBrush,
                    Margin = new Thickness(0, 8, 0, 8)
                })
                {
                    Margin = new Thickness(0)
                };
                doc.Blocks.Add(sep);
                i++;
                continue;
            }

            // 3. Heading (# .. ######)
            var hMatch = HeadingRegex.Match(trimmed);
            if (hMatch.Success)
            {
                var level = hMatch.Groups[1].Value.Length;
                var headingPara = new Paragraph
                {
                    FontWeight = FontWeights.SemiBold,
                    FontSize = level switch
                    {
                        1 => 20,
                        2 => 17,
                        3 => 15,
                        _ => 13.8
                    },
                    Foreground = primaryBrush,
                    Margin = level switch
                    {
                        1 => new Thickness(0, 6, 0, 10),
                        2 => new Thickness(0, 14, 0, 8),
                        3 => new Thickness(0, 10, 0, 6),
                        _ => new Thickness(0, 8, 0, 4)
                    }
                };
                if (level <= 2)
                {
                    headingPara.BorderBrush = borderBrush;
                    headingPara.BorderThickness = new Thickness(0, 0, 0, 1);
                    headingPara.Padding = new Thickness(0, 0, 0, 4);
                }
                AppendInlines(headingPara.Inlines, hMatch.Groups[2].Value, accentBrush, codeBgBrush, monoFont, onLinkClick);
                doc.Blocks.Add(headingPara);
                i++;
                continue;
            }

            // 4. Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteSection = new Section
                {
                    Background = quoteBgBrush,
                    BorderBrush = accentBrush,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 6, 0, 10)
                };

                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var qLine = lines[i].TrimStart();
                    qLine = qLine.Length > 1 && qLine[1] == ' ' ? qLine[2..] : qLine[1..];
                    if (!string.IsNullOrWhiteSpace(qLine))
                    {
                        var qp = new Paragraph
                        {
                            Foreground = secondaryBrush,
                            Margin = new Thickness(0, 2, 0, 2),
                            LineHeight = 20
                        };
                        AppendInlines(qp.Inlines, qLine, accentBrush, codeBgBrush, monoFont, onLinkClick);
                        quoteSection.Blocks.Add(qp);
                    }
                    i++;
                }

                if (quoteSection.Blocks.Count > 0)
                {
                    doc.Blocks.Add(quoteSection);
                }
                continue;
            }

            // 5. Markdown Table (| col1 | col2 | followed by | --- | --- |)
            if (trimmed.Contains('|') && i + 1 < lines.Length && TableSepRegex.IsMatch(lines[i + 1].Trim()))
            {
                var headerCells = SplitTableRow(trimmed);
                i += 2; // skip header + separator
                var dataRows = new List<List<string>>();
                while (i < lines.Length)
                {
                    var rowTrim = lines[i].Trim();
                    if (string.IsNullOrEmpty(rowTrim) || !rowTrim.Contains('|')) break;
                    dataRows.Add(SplitTableRow(rowTrim));
                    i++;
                }

                var colCount = Math.Max(headerCells.Count, dataRows.Count > 0 ? dataRows.Max(r => r.Count) : 0);
                if (colCount > 0)
                {
                    var table = new Table
                    {
                        CellSpacing = 0,
                        Margin = new Thickness(0, 6, 0, 10),
                        BorderBrush = borderBrush,
                        BorderThickness = new Thickness(1)
                    };
                    for (var col = 0; col < colCount; col++)
                    {
                        table.Columns.Add(new TableColumn());
                    }

                    var rg = new TableRowGroup();
                    var hRow = new TableRow { Background = tableHeaderBgBrush };
                    for (var col = 0; col < colCount; col++)
                    {
                        var p = new Paragraph { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0), LineHeight = 19 };
                        if (col < headerCells.Count)
                        {
                            AppendInlines(p.Inlines, headerCells[col], accentBrush, codeBgBrush, monoFont, onLinkClick);
                        }
                        hRow.Cells.Add(new TableCell(p)
                        {
                            Padding = new Thickness(8, 5, 8, 5),
                            BorderBrush = borderBrush,
                            BorderThickness = new Thickness(0, 0, col < colCount - 1 ? 1 : 0, 1)
                        });
                    }
                    rg.Rows.Add(hRow);

                    for (var rIdx = 0; rIdx < dataRows.Count; rIdx++)
                    {
                        var rowCells = dataRows[rIdx];
                        var tRow = new TableRow();
                        for (var col = 0; col < colCount; col++)
                        {
                            var p = new Paragraph { Margin = new Thickness(0), LineHeight = 19 };
                            if (col < rowCells.Count)
                            {
                                AppendInlines(p.Inlines, rowCells[col], accentBrush, codeBgBrush, monoFont, onLinkClick);
                            }
                            tRow.Cells.Add(new TableCell(p)
                            {
                                Padding = new Thickness(8, 5, 8, 5),
                                BorderBrush = borderBrush,
                                BorderThickness = new Thickness(0, 0, col < colCount - 1 ? 1 : 0, rIdx < dataRows.Count - 1 ? 1 : 0)
                            });
                        }
                        rg.Rows.Add(tRow);
                    }

                    table.RowGroups.Add(rg);
                    doc.Blocks.Add(table);
                }
                continue;
            }

            // 6. Bullet or Numbered List (supports indented nested items)
            var ulMatch = UnorderedListRegex.Match(raw);
            var olMatch = !ulMatch.Success ? OrderedListRegex.Match(raw) : null;
            if (ulMatch.Success || olMatch?.Success == true)
            {
                var isOrdered = olMatch?.Success == true;
                var list = new List
                {
                    MarkerStyle = isOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 4, 0, 8),
                    Padding = new Thickness(20, 0, 0, 0)
                };

                var baseIndent = (isOrdered ? olMatch!.Groups[1].Value : ulMatch.Groups[1].Value).Length;
                ListItem? lastItem = null;

                while (i < lines.Length)
                {
                    var curRaw = lines[i];
                    var curUl = UnorderedListRegex.Match(curRaw);
                    var curOl = !curUl.Success ? OrderedListRegex.Match(curRaw) : null;
                    if (!curUl.Success && curOl?.Success != true)
                    {
                        break;
                    }

                    var curOrdered = curOl?.Success == true;
                    var curIndent = (curOrdered ? curOl!.Groups[1].Value : curUl.Groups[1].Value).Length;
                    var curText = curOrdered ? curOl!.Groups[2].Value : curUl.Groups[2].Value;

                    if (curIndent > baseIndent && lastItem is not null)
                    {
                        var subList = lastItem.Blocks.OfType<List>().LastOrDefault();
                        if (subList is null)
                        {
                            subList = new List
                            {
                                MarkerStyle = curOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Circle,
                                Margin = new Thickness(0, 2, 0, 2),
                                Padding = new Thickness(18, 0, 0, 0)
                            };
                            lastItem.Blocks.Add(subList);
                        }

                        var subPara = new Paragraph { Margin = new Thickness(0, 2, 0, 2), LineHeight = 20 };
                        AppendInlines(subPara.Inlines, curText, accentBrush, codeBgBrush, monoFont, onLinkClick);
                        subList.ListItems.Add(new ListItem(subPara));
                    }
                    else
                    {
                        if (curOrdered != isOrdered && curIndent <= baseIndent)
                        {
                            break;
                        }
                        var itemPara = new Paragraph { Margin = new Thickness(0, 3, 0, 3), LineHeight = 21 };
                        AppendInlines(itemPara.Inlines, curText, accentBrush, codeBgBrush, monoFont, onLinkClick);
                        lastItem = new ListItem(itemPara);
                        list.ListItems.Add(lastItem);
                    }

                    i++;
                }

                doc.Blocks.Add(list);
                continue;
            }

            // 7. Standard paragraph (join consecutive plain lines until blank or block starter)
            var paraLines = new List<string> { trimmed };
            i++;
            while (i < lines.Length)
            {
                var nextRaw = lines[i];
                var nextTrim = nextRaw.Trim();
                if (string.IsNullOrEmpty(nextTrim)
                    || nextTrim.StartsWith("```", StringComparison.Ordinal)
                    || nextTrim.StartsWith('>')
                    || HeadingRegex.IsMatch(nextTrim)
                    || HrRegex.IsMatch(nextTrim)
                    || UnorderedListRegex.IsMatch(nextRaw)
                    || OrderedListRegex.IsMatch(nextRaw))
                {
                    break;
                }
                paraLines.Add(nextTrim);
                i++;
            }

            var para = new Paragraph
            {
                Margin = new Thickness(0, 4, 0, 8),
                LineHeight = 21
            };
            AppendInlines(para.Inlines, string.Join(" ", paraLines), accentBrush, codeBgBrush, monoFont, onLinkClick);
            doc.Blocks.Add(para);
        }

        return doc;
    }

    private static void AppendInlines(
        InlineCollection target,
        string text,
        Brush accentBrush,
        Brush codeBgBrush,
        FontFamily monoFont,
        Action<string> onLinkClick)
    {
        var cursor = 0;
        foreach (Match m in InlineTokenRegex.Matches(text))
        {
            if (m.Index > cursor)
            {
                target.Add(new Run(text[cursor..m.Index]));
            }

            if (m.Groups[1].Success)
            {
                // Inline `code`
                target.Add(new Run(" " + m.Groups[1].Value + " ")
                {
                    FontFamily = monoFont,
                    FontSize = 12.3,
                    Background = codeBgBrush
                });
            }
            else if (m.Groups[2].Success && m.Groups[3].Success)
            {
                // Link [label](url)
                var label = m.Groups[2].Value;
                var rawUrl = m.Groups[3].Value.Trim();
                var resolvedUrl = rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? rawUrl
                    : RepoBlobBaseUrl + rawUrl.TrimStart('.', '/');

                var link = new Hyperlink(new Run(label))
                {
                    Foreground = accentBrush,
                    ToolTip = resolvedUrl
                };
                link.Click += (_, _) => onLinkClick(resolvedUrl);
                target.Add(link);
            }
            else if (m.Groups[4].Success)
            {
                // ***bold italic***
                var span = new Bold(new Italic());
                AppendInlines(span.Inlines, m.Groups[4].Value, accentBrush, codeBgBrush, monoFont, onLinkClick);
                target.Add(span);
            }
            else if (m.Groups[5].Success)
            {
                // **bold**
                var bold = new Bold();
                AppendInlines(bold.Inlines, m.Groups[5].Value, accentBrush, codeBgBrush, monoFont, onLinkClick);
                target.Add(bold);
            }
            else if (m.Groups[6].Success)
            {
                // ~~strikethrough~~
                var strike = new Run(m.Groups[6].Value)
                {
                    TextDecorations = TextDecorations.Strikethrough
                };
                target.Add(strike);
            }
            else if (m.Groups[7].Success)
            {
                // *italic*
                var italic = new Italic();
                AppendInlines(italic.Inlines, m.Groups[7].Value, accentBrush, codeBgBrush, monoFont, onLinkClick);
                target.Add(italic);
            }

            cursor = m.Index + m.Length;
        }

        if (cursor < text.Length)
        {
            target.Add(new Run(text[cursor..]));
        }
    }

    private static List<string> SplitTableRow(string row)
    {
        var trimmed = row.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static Brush ResolveBrush(FrameworkElement? host, string key, Brush fallback)
    {
        if (host?.TryFindResource(key) is Brush b1) return b1;
        if (Application.Current?.TryFindResource(key) is Brush b2) return b2;
        return fallback;
    }
}
