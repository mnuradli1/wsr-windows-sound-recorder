using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfList = System.Windows.Documents.List;
using WpfParagraph = System.Windows.Documents.Paragraph;
using WpfRun = System.Windows.Documents.Run;

namespace WSR.Windows.Services;

/// <summary>
/// Converts Markdown meeting summaries into a native WPF FlowDocument using
/// Markdig and dynamic theme resources (Light / Dark / High Contrast). Zero
/// WebView2 dependency, full UI Automation and native copy/selection support.
/// </summary>
public static class MarkdownFlowDocumentBuilder
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public static FlowDocument Build(string? markdown)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(12),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 14.5,
            LineHeight = 22
        };
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "TextPrimaryBrush");

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return doc;
        }

        var parsed = Markdown.Parse(markdown, Pipeline);
        foreach (var block in parsed)
        {
            var wpfBlock = ConvertBlock(block);
            if (wpfBlock is not null)
            {
                doc.Blocks.Add(wpfBlock);
            }
        }

        return doc;
    }

    private static WpfBlock? ConvertBlock(Markdig.Syntax.Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var paragraph = new WpfParagraph
                {
                    FontWeight = FontWeights.SemiBold,
                    FontSize = heading.Level switch
                    {
                        1 => 20,
                        2 => 17,
                        _ => 15.5
                    },
                    Margin = new Thickness(0, heading.Level == 1 ? 4 : 12, 0, 6)
                };
                paragraph.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
                AppendInlines(paragraph.Inlines, heading.Inline);
                return paragraph;
            }
            case ParagraphBlock paragraphBlock:
            {
                var paragraph = new WpfParagraph { Margin = new Thickness(0, 0, 0, 8) };
                paragraph.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
                AppendInlines(paragraph.Inlines, paragraphBlock.Inline);
                return paragraph;
            }
            case ListBlock listBlock:
            {
                var list = new WpfList
                {
                    MarkerStyle = listBlock.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 2, 0, 10),
                    Padding = new Thickness(20, 0, 0, 0)
                };
                foreach (var itemObj in listBlock)
                {
                    if (itemObj is not ListItemBlock itemBlock)
                    {
                        continue;
                    }

                    var listItem = new ListItem { Margin = new Thickness(0, 2, 0, 4) };
                    foreach (var child in itemBlock)
                    {
                        var converted = ConvertBlock(child);
                        if (converted is not null)
                        {
                            listItem.Blocks.Add(converted);
                        }
                    }

                    list.ListItems.Add(listItem);
                }

                return list;
            }
            case QuoteBlock quoteBlock:
            {
                var section = new Section
                {
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 4, 4, 4),
                    Margin = new Thickness(0, 4, 0, 10)
                };
                section.SetResourceReference(System.Windows.Documents.Block.BorderBrushProperty, "AccentBrush");
                foreach (var child in quoteBlock)
                {
                    var converted = ConvertBlock(child);
                    if (converted is not null)
                    {
                        section.Blocks.Add(converted);
                    }
                }

                return section;
            }
            case CodeBlock codeBlock:
            {
                var paragraph = new WpfParagraph
                {
                    FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 13,
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 4, 0, 10)
                };
                paragraph.SetResourceReference(TextElement.BackgroundProperty, "PanelSurfaceBrush");
                paragraph.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
                paragraph.Inlines.Add(new WpfRun(codeBlock.Lines.ToString()));
                return paragraph;
            }
            default:
                return null;
        }
    }

    private static void AppendInlines(InlineCollection target, ContainerInline? container)
    {
        if (container is null)
        {
            return;
        }

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new WpfRun(literal.Content.ToString()));
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case CodeInline code:
                {
                    var run = new WpfRun(code.Content)
                    {
                        FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 13
                    };
                    run.SetResourceReference(TextElement.BackgroundProperty, "PanelSurfaceBrush");
                    target.Add(run);
                    break;
                }
                case EmphasisInline emphasis:
                {
                    Span span = emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    AppendInlines(span.Inlines, emphasis);
                    target.Add(span);
                    break;
                }
                case LinkInline link:
                {
                    var span = new Span();
                    span.SetResourceReference(TextElement.ForegroundProperty, "AccentTextBrush");
                    AppendInlines(span.Inlines, link);
                    if (span.Inlines.Count == 0 && !string.IsNullOrWhiteSpace(link.Url))
                    {
                        span.Inlines.Add(new WpfRun(link.Url));
                    }

                    target.Add(span);
                    break;
                }
                case ContainerInline nested:
                    AppendInlines(target, nested);
                    break;
            }
        }
    }
}
