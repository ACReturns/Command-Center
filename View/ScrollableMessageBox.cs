using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace CommandCenter.View
{
    /// <summary>
    /// The app's popup (the "Option C" redesign). Drop-in replacement for MessageBox.Show - same
    /// arguments, same MessageBoxResult - so every existing call site gets the new look:
    ///  - a coloured top edge + icon for the kind of message (blue = question/info, amber/yellow =
    ///    warning, red = error or a destructive confirm), themed for light and dark mode;
    ///  - the caption in the top strip, a bold headline, then the message;
    ///  - every Windows path in the text pulled out into its own highlighted box (bronze/amber
    ///    monospace, last folder bold) with Copy and Open-folder buttons - a "Label:" line right
    ///    above a path becomes that box's label;
    ///  - "This can't be undone" lines turned into a red callout, stack traces folded into a
    ///    collapsed "Technical details" section, and a trailing "Continue?" dropped (the buttons ask);
    ///  - buttons that can say what they do (primaryText/secondaryText) instead of Yes/No.
    /// Long messages scroll inside the dialog instead of growing it off the screen, and "Copy
    /// message" puts the full original text on the clipboard.
    /// </summary>
    public static class ScrollableMessageBox
    {
        private const double DialogWidth = 560;

        public static MessageBoxResult Show(string text, string caption,
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None,
            string? primaryText = null,
            string? secondaryText = null,
            bool destructive = false) =>
            Show(null, text, caption, button, icon, defaultResult, primaryText, secondaryText, destructive);

        public static MessageBoxResult Show(Window? owner, string text, string caption,
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None,
            string? primaryText = null,
            string? secondaryText = null,
            bool destructive = false)
        {
            // Popups are WPF windows now (MessageBox.Show was thread-agnostic), so hop onto the UI
            // thread if a caller ever raises one from a background task.
            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(() => Show(owner, text, caption, button, icon, defaultResult, primaryText, secondaryText, destructive));
            }

            owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
            if (owner != null && !owner.IsVisible) owner = null;

            var blocks = Parse(text ?? string.Empty, button);
            string? headline = TakeHeadline(blocks);

            var kind = destructive ? Kind.Danger : icon switch
            {
                MessageBoxImage.Error => Kind.Danger,
                MessageBoxImage.Warning => Kind.Warning,
                MessageBoxImage.Question => Kind.Ask,
                MessageBoxImage.Information => Kind.Info,
                _ => Kind.Info
            };

            var result = button is MessageBoxButton.OK ? MessageBoxResult.OK
                       : button is MessageBoxButton.YesNo ? MessageBoxResult.No
                       : MessageBoxResult.Cancel;

            var workArea = SystemParameters.WorkArea;
            var window = new Window
            {
                Title = caption,
                Width = DialogWidth,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = owner == null,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                MaxHeight = workArea.Height * 0.9,
                Owner = owner
            };
            if (Application.Current?.TryFindResource("AppWindowStyle") is Style windowStyle) window.Style = windowStyle;
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 36,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });

            var accent = Res(kind switch { Kind.Danger => "Brush.Danger", Kind.Warning => "Brush.Warning", _ => "Brush.Accent" });

            var frame = new Border
            {
                BorderThickness = new Thickness(1, 3, 1, 1),
                BorderBrush = accent,
                Background = Res("Brush.Card")
            };
            var root = new DockPanel { LastChildFill = true };
            frame.Child = root;

            // ---- Top strip: status dot, caption (the feature that raised it), close ----
            var strip = new Border
            {
                BorderBrush = Res("Brush.Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(14, 0, 4, 0),
                Height = 36
            };
            var stripGrid = new Grid();
            stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var captionText = new TextBlock
            {
                Text = headline != null ? caption : "Maple Central",
                FontFamily = (Res<FontFamily>("Font.Mono") ?? new FontFamily("Consolas")),
                FontSize = 12,
                Foreground = Res("Brush.Muted"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var close = new Button
            {
                Content = "\uE8BB",
                ToolTip = "Close",
                IsCancel = false,
                Style = Res<Style>("IconButton")
            };
            WindowChrome.SetIsHitTestVisibleInChrome(close, true);
            close.Click += (_, _) => window.Close();
            Grid.SetColumn(dot, 0); Grid.SetColumn(captionText, 1); Grid.SetColumn(close, 2);
            stripGrid.Children.Add(dot); stripGrid.Children.Add(captionText); stripGrid.Children.Add(close);
            strip.Child = stripGrid;
            DockPanel.SetDock(strip, Dock.Top);
            root.Children.Add(strip);

            // ---- Footer: Copy message (left), buttons (right) ----
            var footer = new Border
            {
                BorderBrush = Res("Brush.Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(14, 10, 14, 10)
            };
            var footerDock = new DockPanel { LastChildFill = false };
            var copyAll = new Button { Content = "Copy message", Style = Res<Style>("GhostButton"), ToolTip = "Copy the full message to the clipboard" };
            copyAll.Click += (_, _) => TryCopy(caption + Environment.NewLine + Environment.NewLine + text);
            DockPanel.SetDock(copyAll, Dock.Left);
            footerDock.Children.Add(copyAll);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(buttons, Dock.Right);
            footerDock.Children.Add(buttons);
            footer.Child = footerDock;
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            // ---- Body (scrolls when long) ----
            var body = new StackPanel { Margin = new Thickness(18, 16, 18, 18) };
            var headRow = new Grid();
            headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var glyph = new TextBlock
            {
                Text = kind switch { Kind.Danger => destructive && icon != MessageBoxImage.Error ? "\uE7BA" : "\uEA39", Kind.Warning => "\uE7BA", Kind.Ask => "\uE9CE", _ => "\uE946" },
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 20,
                Foreground = accent,
                Margin = new Thickness(0, 1, 12, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            var headText = new TextBlock
            {
                Text = headline ?? caption,
                FontSize = 16.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Res("Brush.Text")
            };
            Grid.SetColumn(glyph, 0); Grid.SetColumn(headText, 1);
            headRow.Children.Add(glyph); headRow.Children.Add(headText);
            body.Children.Add(headRow);

            var content = new StackPanel { Margin = new Thickness(32, 6, 0, 0) };
            foreach (var block in blocks)
            {
                content.Children.Add(Render(block));
            }
            body.Children.Add(content);

            var scroller = new ScrollViewer
            {
                Content = body,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(200, workArea.Height * 0.9 - 140)
            };
            root.Children.Add(scroller);

            void AddButton(string label, MessageBoxResult value, bool isPrimary, bool isCancel)
            {
                var b = new Button
                {
                    Content = label,
                    MinWidth = 88,
                    Margin = new Thickness(8, 0, 0, 0),
                    IsCancel = isCancel,
                    Style = isPrimary
                        ? Res<Style>(destructive ? "DangerButton" : "PrimaryButton")
                        : Res<Style>(typeof(Button))
                };
                b.IsDefault = defaultResult == MessageBoxResult.None ? isPrimary : defaultResult == value;
                b.Click += (_, _) =>
                {
                    result = value;
                    window.Close();
                };
                buttons.Children.Add(b);
            }

            // Secondary (No/Cancel) sits left of the primary (Yes/OK), Windows 11 style.
            switch (button)
            {
                case MessageBoxButton.YesNo:
                    AddButton(secondaryText ?? "No", MessageBoxResult.No, false, true);
                    AddButton(primaryText ?? "Yes", MessageBoxResult.Yes, true, false);
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddButton("Cancel", MessageBoxResult.Cancel, false, true);
                    AddButton(secondaryText ?? "No", MessageBoxResult.No, false, false);
                    AddButton(primaryText ?? "Yes", MessageBoxResult.Yes, true, false);
                    break;
                case MessageBoxButton.OKCancel:
                    AddButton(secondaryText ?? "Cancel", MessageBoxResult.Cancel, false, true);
                    AddButton(primaryText ?? "OK", MessageBoxResult.OK, true, false);
                    break;
                default:
                    AddButton(primaryText ?? "OK", MessageBoxResult.OK, true, true);
                    break;
            }

            window.Content = frame;
            window.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { window.Close(); e.Handled = true; }
            };
            window.Loaded += (_, _) =>
            {
                foreach (var child in buttons.Children)
                {
                    if (child is Button { IsDefault: true } def) { def.Focus(); break; }
                }
            };

            Beep(icon);
            window.ShowDialog();
            return result;
        }

        // ------------------------------------------------------------------ parsing

        private enum Kind { Info, Ask, Warning, Danger }
        private enum BlockKind { Text, Path, Undoable, Details }

        private sealed record Block(BlockKind Kind, string Text, string? Label = null);

        // "C:\..." or "\\server\share..." taking up the whole (trimmed) line.
        private static readonly Regex WholePath = new(@"^(?:[A-Za-z]:\\|\\\\)[^\r\n<>|""?*]*$", RegexOptions.Compiled);
        // "GMS (C:\...)" -> label GMS, path C:\...
        private static readonly Regex NamedPath = new(@"^(.+?)\s*\(((?:[A-Za-z]:\\|\\\\).*)\)\s*$", RegexOptions.Compiled);

        private static List<Block> Parse(string text, MessageBoxButton button)
        {
            var blocks = new List<Block>();
            var normalized = text.Replace("\r\n", "\n").Trim();
            var paragraphs = Regex.Split(normalized, @"\n\s*\n");

            foreach (var rawParagraph in paragraphs)
            {
                var lines = rawParagraph.Split('\n');

                // Stack traces / big exception dumps fold away under "Technical details".
                if (lines.Count(l => l.TrimStart().StartsWith("at ", StringComparison.Ordinal)) >= 2)
                {
                    blocks.Add(new Block(BlockKind.Details, rawParagraph.Trim()));
                    continue;
                }

                var pending = new List<string>();
                void FlushText()
                {
                    if (pending.Count == 0) return;
                    var joined = string.Join("\n", pending).Trim();
                    pending.Clear();
                    if (joined.Length == 0) return;
                    if (button != MessageBoxButton.OK && joined.Equals("Continue?", StringComparison.OrdinalIgnoreCase)) return;
                    if (joined.Contains("can't be undone", StringComparison.OrdinalIgnoreCase) ||
                        joined.Contains("cannot be undone", StringComparison.OrdinalIgnoreCase))
                    {
                        var cleaned = Regex.Replace(joined, @"\s*Continue\?\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();
                        blocks.Add(new Block(BlockKind.Undoable, cleaned));
                        return;
                    }
                    blocks.Add(new Block(BlockKind.Text, joined));
                }

                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    var named = NamedPath.Match(line);
                    if (WholePath.IsMatch(line) || named.Success)
                    {
                        // A "Label:" line straight above the path becomes the path box's label.
                        string? label = null;
                        if (pending.Count > 0 && pending[^1].TrimEnd().EndsWith(":", StringComparison.Ordinal))
                        {
                            label = pending[^1].Trim().TrimEnd(':').Trim();
                            pending.RemoveAt(pending.Count - 1);
                        }
                        FlushText();
                        if (named.Success)
                        {
                            var name = named.Groups[1].Value.Trim();
                            label = label == null ? name : $"{label} · {name}";
                            blocks.Add(new Block(BlockKind.Path, named.Groups[2].Value.Trim(), label));
                        }
                        else
                        {
                            blocks.Add(new Block(BlockKind.Path, line, label));
                        }
                        continue;
                    }
                    pending.Add(lines[i]);
                }
                FlushText();
            }
            return blocks;
        }

        // The first short single-line text block becomes the bold headline; otherwise the caption is.
        private static string? TakeHeadline(List<Block> blocks)
        {
            if (blocks.Count == 0 || blocks[0].Kind != BlockKind.Text) return null;
            var first = blocks[0].Text;
            if (first.Contains('\n') || first.Length > 120) return null;
            blocks.RemoveAt(0);
            return first;
        }

        // ------------------------------------------------------------------ rendering

        private static UIElement Render(Block block) => block.Kind switch
        {
            BlockKind.Path => RenderPath(block.Text, block.Label),
            BlockKind.Undoable => RenderCallout(block.Text),
            BlockKind.Details => RenderDetails(block.Text),
            _ => new TextBlock
            {
                Text = block.Text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13.5,
                LineHeight = 20,
                Foreground = Res("Brush.Muted"),
                Margin = new Thickness(0, 6, 0, 4)
            }
        };

        private static UIElement RenderPath(string path, string? label)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
            if (!string.IsNullOrEmpty(label))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Res("Brush.Muted"),
                    Margin = new Thickness(0, 0, 0, 5),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var box = new Border { Style = Res<Style>("PathBox"), Padding = new Thickness(10, 6, 4, 6) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var folderGlyph = new TextBlock
            {
                Text = "\uE8B7",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13,
                Foreground = Res("Brush.Path"),
                Margin = new Thickness(0, 2, 8, 0),
                VerticalAlignment = VerticalAlignment.Top
            };

            // Everything up to the last folder dimmer, the last folder/file name bold.
            int cut = path.TrimEnd('\\').LastIndexOf('\\');
            string head = cut >= 0 ? path.Substring(0, cut + 1) : string.Empty;
            string leaf = cut >= 0 ? path.Substring(cut + 1) : path;
            var pathText = new TextBlock
            {
                FontFamily = (Res<FontFamily>("Font.Mono") ?? new FontFamily("Consolas")),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            pathText.Inlines.Add(new System.Windows.Documents.Run(head) { Foreground = Res("Brush.PathDim") });
            pathText.Inlines.Add(new System.Windows.Documents.Run(leaf) { Foreground = Res("Brush.Path"), FontWeight = FontWeights.SemiBold });

            var copy = new Button { Content = "\uE8C8", ToolTip = "Copy path", Style = Res<Style>("IconButton"), VerticalAlignment = VerticalAlignment.Top };
            copy.Click += (_, _) => TryCopy(path);
            var open = new Button { Content = "\uE838", ToolTip = "Open in File Explorer", Style = Res<Style>("IconButton"), VerticalAlignment = VerticalAlignment.Top };
            open.Click += (_, _) => OpenInExplorer(path);
            open.IsEnabled = Directory.Exists(path) || File.Exists(path) || Directory.Exists(Path.GetDirectoryName(path.TrimEnd('\\')) ?? string.Empty);

            Grid.SetColumn(folderGlyph, 0); Grid.SetColumn(pathText, 1); Grid.SetColumn(copy, 2); Grid.SetColumn(open, 3);
            grid.Children.Add(folderGlyph); grid.Children.Add(pathText); grid.Children.Add(copy); grid.Children.Add(open);
            box.Child = grid;
            panel.Children.Add(box);
            return panel;
        }

        private static UIElement RenderCallout(string text)
        {
            var border = new Border { Style = Res<Style>("DangerCallout"), Margin = new Thickness(0, 10, 0, 2) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = "\uE7BA",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13,
                Margin = new Thickness(0, 2, 8, 0),
                VerticalAlignment = VerticalAlignment.Top
            });
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, MaxWidth = 440 });
            border.Child = row;
            return border;
        }

        private static UIElement RenderDetails(string text)
        {
            var expander = new Expander
            {
                Header = new TextBlock { Text = "Technical details", FontSize = 12.5, FontWeight = FontWeights.Normal, Foreground = Res("Brush.Muted") },
                Margin = new Thickness(0, 10, 0, 0),
                IsExpanded = false
            };
            var box = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                Style = Res<Style>("MonoTextBox"),
                FontSize = 11.5,
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalContentAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 0, 0)
            };
            expander.Content = box;
            return expander;
        }

        // ------------------------------------------------------------------ helpers

        private static Brush Res(string key) => ThemeService.Brush(key);

        private static T? Res<T>(object key) where T : class => Application.Current?.TryFindResource(key) as T;

        private static void TryCopy(string text)
        {
            try { Clipboard.SetText(text); } catch { /* clipboard busy - nothing useful to do */ }
        }

        private static void OpenInExplorer(string path)
        {
            try
            {
                var trimmed = path.TrimEnd('\\');
                if (File.Exists(trimmed))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{trimmed}\"") { UseShellExecute = true });
                }
                else
                {
                    var folder = Directory.Exists(trimmed) ? trimmed : Path.GetDirectoryName(trimmed);
                    if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                    }
                }
            }
            catch
            {
                // Explorer refused - the Copy button is still there.
            }
        }

        [DllImport("user32.dll")]
        private static extern bool MessageBeep(uint uType);

        private static void Beep(MessageBoxImage icon)
        {
            uint type = icon switch
            {
                MessageBoxImage.Error => 0x10,       // MB_ICONHAND
                MessageBoxImage.Question => 0x20,    // MB_ICONQUESTION
                MessageBoxImage.Warning => 0x30,     // MB_ICONEXCLAMATION
                MessageBoxImage.Information => 0x40, // MB_ICONASTERISK
                _ => 0xFFFFFFFF
            };
            if (type != 0xFFFFFFFF)
            {
                try { MessageBeep(type); } catch { }
            }
        }
    }
}
