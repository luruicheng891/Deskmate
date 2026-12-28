using System;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMate.App.ViewModels;
using DeskMate.Core.Models;
using DeskMate.Core.Services;

namespace DeskMate.App.Controls;

/// <summary>
/// 文件内容预览的正文区。右侧预览栏与放大窗口共用这一份 ——
/// 同一份文件在两处看到的排版必须一致，抄两份模板迟早会走样。
/// </summary>
public partial class FilePreviewControl : UserControl
{
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private FilePreviewViewModel? _boundPreview;
    private readonly List<(int Start, int Length)> _textMatches = [];
    private readonly List<TextRange> _richMatches = [];
    private int _matchIndex = -1;

    /// <summary>构造控件；内容取自 DataContext 里的 <see cref="FilePreviewViewModel"/>。</summary>
    public FilePreviewControl()
    {
        InitializeComponent();

        // DataContextChanged 是事件而不是可重写的虚方法（FrameworkElement 上只有这个口子）。
        DataContextChanged += (_, _) =>
        {
            CloseFindBar();
            AttachPreviewModel(DataContext as FilePreviewViewModel);
            ScrollCurrentChipIntoViewLater();
            ReportPdfViewportLater();
        };
    }

    private void OnControlPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && _boundPreview is { CanSearchText: true })
        {
            OpenFindBar();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
            e.Handled = true;
        }
    }

    private void OnToggleFindClick(object sender, RoutedEventArgs e)
    {
        if (FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
        }
        else
        {
            OpenFindBar();
        }
    }

    private void OpenFindBar()
    {
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus();
        FindBox.SelectAll();
        RefreshFindMatches();
    }

    private void CloseFindBar()
    {
        if (FindBar is null)
        {
            return;
        }

        FindBar.Visibility = Visibility.Collapsed;
        _textMatches.Clear();
        _richMatches.Clear();
        _matchIndex = -1;
        FindCountText.Text = "0 / 0";
    }

    private void OnCloseFindClick(object sender, RoutedEventArgs e) => CloseFindBar();

    private void OnFindTextChanged(object sender, TextChangedEventArgs e) => RefreshFindMatches();

    private void OnFindBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            StepFindMatch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFindBar();
            e.Handled = true;
        }
    }

    private void OnFindPrevClick(object sender, RoutedEventArgs e) => StepFindMatch(-1);

    private void OnFindNextClick(object sender, RoutedEventArgs e) => StepFindMatch(1);

    private void RefreshFindMatches()
    {
        _textMatches.Clear();
        _richMatches.Clear();
        _matchIndex = -1;

        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query) || _boundPreview is null)
        {
            FindCountText.Text = "0 / 0";
            return;
        }

        if (_boundPreview.ShowText)
        {
            var text = _boundPreview.Text;
            var pos = 0;
            while (pos < text.Length)
            {
                var found = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    break;
                }

                _textMatches.Add((found, query.Length));
                pos = found + Math.Max(1, query.Length);
            }

            if (_textMatches.Count > 0)
            {
                _matchIndex = 0;
                HighlightCurrentMatch();
            }
            else
            {
                FindCountText.Text = "0 / 0";
            }

            return;
        }

        if (_boundPreview.ShowMarkdown && MarkdownViewer.Document is { } doc)
        {
            var pointer = doc.ContentStart;
            while (pointer is not null && pointer.CompareTo(doc.ContentEnd) < 0)
            {
                if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
                {
                    var runText = pointer.GetTextInRun(LogicalDirection.Forward);
                    var pos = 0;
                    while (pos < runText.Length)
                    {
                        var found = runText.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
                        if (found < 0)
                        {
                            break;
                        }

                        var start = pointer.GetPositionAtOffset(found);
                        var end = pointer.GetPositionAtOffset(found + query.Length);
                        if (start is not null && end is not null)
                        {
                            _richMatches.Add(new TextRange(start, end));
                        }

                        pos = found + Math.Max(1, query.Length);
                    }
                }

                pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
            }

            if (_richMatches.Count > 0)
            {
                _matchIndex = 0;
                HighlightCurrentMatch();
            }
            else
            {
                FindCountText.Text = "0 / 0";
            }
        }
    }

    private void StepFindMatch(int delta)
    {
        var total = _boundPreview?.ShowText == true ? _textMatches.Count : _richMatches.Count;
        if (total == 0)
        {
            return;
        }

        _matchIndex = (_matchIndex + delta + total) % total;
        HighlightCurrentMatch();
    }

    private void HighlightCurrentMatch()
    {
        if (_boundPreview?.ShowText == true && _matchIndex >= 0 && _matchIndex < _textMatches.Count)
        {
            var (start, length) = _textMatches[_matchIndex];
            FindCountText.Text = $"{_matchIndex + 1} / {_textMatches.Count}";
            CodeBox.Select(start, length);
            var line = CodeBox.GetLineIndexFromCharacterIndex(start);
            if (line >= 0)
            {
                CodeBox.ScrollToLine(line);
            }

            return;
        }

        if (_boundPreview?.ShowMarkdown == true && _matchIndex >= 0 && _matchIndex < _richMatches.Count)
        {
            var range = _richMatches[_matchIndex];
            FindCountText.Text = $"{_matchIndex + 1} / {_richMatches.Count}";
            MarkdownViewer.Selection.Select(range.Start, range.End);
            if (range.Start.Parent is FrameworkContentElement fce)
            {
                fce.BringIntoView();
            }
        }
    }

    private void AttachPreviewModel(FilePreviewViewModel? preview)
    {
        if (_boundPreview is not null)
        {
            _boundPreview.PropertyChanged -= OnPreviewPropertyChanged;
        }

        _boundPreview = preview;

        if (_boundPreview is not null)
        {
            _boundPreview.PropertyChanged += OnPreviewPropertyChanged;
        }

        RebuildMarkdownDocument();
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FilePreviewViewModel.Blocks) or nameof(FilePreviewViewModel.ShowMarkdown))
        {
            RebuildMarkdownDocument();
        }
    }

    /// <summary>
    /// 用单一只读 <see cref="FlowDocument"/> 渲染 Markdown / Office 块，
    /// 这样才能支持跨段落/跨标题/跨代码块的连续划词复制，并在代码块右上角提供一键复制按钮。
    /// </summary>
    private void RebuildMarkdownDocument()
    {
        if (MarkdownViewer is null)
        {
            return;
        }

        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = FontFamily,
            FontSize = 13,
        };

        if (_boundPreview is null || _boundPreview.Blocks.Count == 0)
        {
            MarkdownViewer.Document = document;
            return;
        }

        foreach (var block in _boundPreview.Blocks)
        {
            switch (block.Kind)
            {
                case MarkdownBlockKind.Code:
                {
                    var section = new Section
                    {
                        Margin = new Thickness(0, 4, 0, 6),
                        Padding = new Thickness(10, 8, 10, 8),
                    };
                    section.SetResourceReference(TextElement.BackgroundProperty, "SurfaceHoverBrush");

                    var paragraph = new Paragraph
                    {
                        Margin = new Thickness(0),
                        FontFamily = MonoFont,
                        FontSize = 12.5,
                    };

                    var copyButton = new Button
                    {
                        Content = "复制",
                        FontSize = 11,
                        Padding = new Thickness(7, 2, 7, 2),
                        Cursor = Cursors.Hand,
                        ToolTip = "复制代码",
                    };
                    if (TryFindResource("GhostButtonStyle") is Style ghostStyle)
                    {
                        copyButton.Style = ghostStyle;
                    }

                    var codeText = block.Text;
                    copyButton.Click += (_, _) => CopyCodeBlock(copyButton, codeText);

                    var floater = new Floater(new BlockUIContainer(copyButton))
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(8, 0, 0, 4),
                        Padding = new Thickness(0),
                    };

                    paragraph.Inlines.Add(floater);
                    AppendHighlightedCodeRuns(paragraph.Inlines, codeText);
                    section.Blocks.Add(paragraph);
                    document.Blocks.Add(section);
                    break;
                }

                case MarkdownBlockKind.Table:
                {
                    document.Blocks.Add(BuildMarkdownTable(block.Text));
                    break;
                }

                case MarkdownBlockKind.Divider:
                {
                    var rule = new Border
                    {
                        Height = 1,
                        Margin = new Thickness(0, 6, 0, 6),
                    };
                    rule.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
                    document.Blocks.Add(new BlockUIContainer(rule) { Margin = new Thickness(0) });
                    break;
                }

                case MarkdownBlockKind.Heading:
                {
                    var (fontSize, topMargin, bottomMargin) = block.Level switch
                    {
                        1 => (19.5, 10d, 5d),
                        2 => (16.5, 8d, 4d),
                        _ => (14.5, 6d, 3d),
                    };
                    var paragraph = new Paragraph
                    {
                        FontWeight = FontWeights.SemiBold,
                        FontSize = fontSize,
                        Margin = new Thickness(0, topMargin, 0, bottomMargin),
                    };
                    AppendInlineRuns(paragraph.Inlines, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
                }

                case MarkdownBlockKind.Quote:
                {
                    var paragraph = new Paragraph
                    {
                        FontStyle = FontStyles.Italic,
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(10, 2, 0, 2),
                        Margin = new Thickness(0, 3, 0, 4),
                    };
                    paragraph.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
                    paragraph.SetResourceReference(Block.BorderBrushProperty, "StrokeBrush");
                    AppendInlineRuns(paragraph.Inlines, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
                }

                case MarkdownBlockKind.Bullet:
                {
                    var paragraph = new Paragraph
                    {
                        TextIndent = -14,
                        Margin = new Thickness(14, 2, 0, 3),
                    };
                    var marker = new Run("· ");
                    marker.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
                    paragraph.Inlines.Add(marker);
                    AppendInlineRuns(paragraph.Inlines, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
                }

                case MarkdownBlockKind.Numbered:
                {
                    var paragraph = new Paragraph
                    {
                        TextIndent = -20,
                        Margin = new Thickness(20, 2, 0, 3),
                    };
                    var marker = new Run($"{block.Level}. ");
                    marker.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
                    paragraph.Inlines.Add(marker);
                    AppendInlineRuns(paragraph.Inlines, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
                }

                default:
                {
                    var paragraph = new Paragraph
                    {
                        Margin = new Thickness(0, 2, 0, 4),
                    };
                    AppendInlineRuns(paragraph.Inlines, block.Text);
                    document.Blocks.Add(paragraph);
                    break;
                }
            }
        }

        MarkdownViewer.Document = document;
    }

    private static Table BuildMarkdownTable(string rawTable)
    {
        var lines = rawTable.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var table = new Table
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 6, 0, 8),
            BorderThickness = new Thickness(1),
        };
        table.SetResourceReference(Table.BorderBrushProperty, "StrokeBrush");

        var parsedRows = new List<string[]>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == 1)
            {
                continue; // 跳过表头分隔线
            }

            var cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            parsedRows.Add(cells);
        }

        var colCount = parsedRows.Count > 0 ? parsedRows.Max(r => r.Length) : 0;
        for (var c = 0; c < colCount; c++)
        {
            table.Columns.Add(new TableColumn());
        }

        var group = new TableRowGroup();
        for (var r = 0; r < parsedRows.Count; r++)
        {
            var row = new TableRow();
            var isHeader = r == 0;
            if (isHeader)
            {
                row.SetResourceReference(TableRow.BackgroundProperty, "SurfaceHoverBrush");
            }
            else if (r % 2 == 0)
            {
                row.SetResourceReference(TableRow.BackgroundProperty, "WindowBackgroundBrush");
            }

            var cells = parsedRows[r];
            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < cells.Length ? cells[c] : string.Empty;
                var para = new Paragraph
                {
                    Margin = new Thickness(0),
                    FontSize = 12.5,
                    FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                };
                AppendInlineRuns(para.Inlines, cellText);

                var cell = new TableCell(para)
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderThickness = new Thickness(0, 0, c < colCount - 1 ? 1 : 0, r < parsedRows.Count - 1 ? 1 : 0),
                };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "DividerBrush");
                row.Cells.Add(cell);
            }

            group.Rows.Add(row);
        }

        table.RowGroups.Add(group);
        return table;
    }

    private static readonly Regex CodeTokenRegex = new(
        @"(?<comment>//[^\n]*|#[^\n]*)|(?<string>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')|(?<keyword>\b(?:public|private|protected|internal|static|readonly|sealed|class|struct|record|interface|enum|void|int|long|double|float|bool|string|var|let|const|function|def|return|if|else|elif|for|foreach|while|switch|case|break|continue|await|async|import|export|from|using|namespace|true|false|null|None|new|try|catch|finally|throw|in|is|not|and|or)\b)|(?<number>\b\d+(?:\.\d+)?\b)",
        RegexOptions.Compiled);

    private static void AppendHighlightedCodeRuns(InlineCollection inlines, string code)
    {
        var index = 0;
        foreach (Match match in CodeTokenRegex.Matches(code))
        {
            if (match.Index > index)
            {
                inlines.Add(new Run(code[index..match.Index]));
            }

            var run = new Run(match.Value);
            if (match.Groups["comment"].Success)
            {
                run.FontStyle = FontStyles.Italic;
                run.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");
            }
            else if (match.Groups["string"].Success)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "SuccessBrush");
            }
            else if (match.Groups["keyword"].Success)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            }
            else if (match.Groups["number"].Success)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "WarningBrush");
            }

            inlines.Add(run);
            index = match.Index + match.Length;
        }

        if (index < code.Length)
        {
            inlines.Add(new Run(code[index..]));
        }
    }

    private static void AppendInlineRuns(InlineCollection inlines, string text)
    {
        foreach (var (part, style) in MarkdownBlocks.Inline(text))
        {
            var run = new Run(part);

            switch (style)
            {
                case MarkdownInlineStyle.Bold:
                    run.FontWeight = FontWeights.SemiBold;
                    break;

                case MarkdownInlineStyle.Code:
                    run.FontFamily = MonoFont;
                    run.SetResourceReference(TextElement.BackgroundProperty, "SurfaceHoverBrush");
                    break;
            }

            inlines.Add(run);
        }
    }

    private static void CopyCodeBlock(Button button, string text)
    {
        try
        {
            Clipboard.SetText(text);
            button.Content = "已复制";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                button.Content = "复制";
            };
            timer.Start();
        }
        catch
        {
            // 剪贴板偶发被占用时静默忽略，不抛崩溃
        }
    }

    private void OnImagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || DataContext is not FilePreviewViewModel preview || !preview.ShowImage)
        {
            return;
        }

        if (e.Delta > 0)
        {
            preview.ImageZoomInCommand.Execute(null);
        }
        else if (e.Delta < 0)
        {
            preview.ImageZoomOutCommand.Execute(null);
        }

        e.Handled = true;
    }

    /// <summary>
    /// 换文件之后把当前那枚胶囊滚进视野。不滚的话高亮的那枚可能停在横向另一端，
    /// 用户看到的是一排行到末尾的文件，以为「切过去没反应」。
    /// </summary>
    private void ScrollCurrentChipIntoViewLater()
    {
        if (ChipHost is null)
        {
            return;
        }

        // 容器要等布局生成完才拿得到，Loaded 优先级正好卡在「量完了但还没画下一帧」。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var current = ChipHost.Items.OfType<FileChipViewModel>().FirstOrDefault(chip => chip.IsCurrent);

            if (current is not null && ChipHost.ItemContainerGenerator.ContainerFromItem(current) is FrameworkElement container)
            {
                container.BringIntoView();
            }
        }), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// PDF 的渲染尺寸只能由界面报上来：视图模型不知道自己会被摆多宽，
    /// 而「渲多少像素」必须按显示宽度 × 系统缩放算，否则就是拿一张大图让 WPF 缩小，字会糊。
    /// </summary>
    private void OnPdfViewportChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ScrollViewer viewport || DataContext is not FilePreviewViewModel preview)
        {
            return;
        }

        // 减掉内边距：ScrollViewer 的 ActualWidth 含 Padding，按它渲会宽出一条横向滚动条。
        var usable = e.NewSize.Width - viewport.Padding.Left - viewport.Padding.Right;

        preview.SetPdfViewport(usable, VisualTreeHelper.GetDpi(viewport).DpiScaleX);
    }

    /// <summary>
    /// 换文件时补报一次宽度。
    /// <para>
    /// 只有 <see cref="OnPdfViewportChanged"/> 一条路不够：在同层从一个 PDF 翻到下一个 PDF，
    /// 栏子宽度一点没变 → 不会再发 SizeChanged → 新挂上来的视图模型一辈子不知道自己要渲多宽，
    /// 于是 ShowPageAsync 按「还没量到」静默退出，屏幕上就是一块空白。
    /// 延一拍是因为换 DataContext 的当口 ActualWidth 可能还是 0。
    /// </para>
    /// </summary>
    private void ReportPdfViewportLater()
    {
        if (PdfViewport is null)
        {
            return; // 首帧之前控件还没建完，构造期的那次 DataContextChanged 走这里
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (DataContext is not FilePreviewViewModel preview || PdfViewport.ActualWidth <= 0)
            {
                return;
            }

            var usable = PdfViewport.ActualWidth - PdfViewport.Padding.Left - PdfViewport.Padding.Right;
            preview.SetPdfViewport(usable, VisualTreeHelper.GetDpi(PdfViewport).DpiScaleX);
        }), DispatcherPriority.Loaded);
    }
}
