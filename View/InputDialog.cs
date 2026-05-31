using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OllamaModelCreator.View
{
    // Minimal dark-themed text prompt with a custom (chromeless) title bar.
    // Returns the entered string, or null if cancelled.
    public static class InputDialog
    {
        private static readonly Color PanelBg   = Color.FromRgb(0x0B, 0x15, 0x25);
        private static readonly Color HeaderBg  = Color.FromRgb(0x0E, 0x1B, 0x2E);
        private static readonly Color Border    = Color.FromRgb(0x1E, 0x3A, 0x5F);
        private static readonly Color Accent    = Color.FromRgb(0x22, 0xD3, 0xEE);
        private static readonly Color FieldBg   = Color.FromRgb(0x07, 0x10, 0x20);
        private static readonly Color Text       = Color.FromRgb(0xE2, 0xE8, 0xF0);
        private static readonly Color SubText    = Color.FromRgb(0x7D, 0xD3, 0xFC);

        public static string? Prompt(string title, string message, string defaultValue = "")
        {
            var window = new Window
            {
                Width = 400,
                Height = 184,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = false,
                Background = Brushes.Transparent,
                AllowsTransparency = true,
                Owner = Application.Current?.MainWindow
            };

            // Outer border (acts as the window frame).
            var shell = new Border
            {
                Background = new SolidColorBrush(PanelBg),
                BorderBrush = new SolidColorBrush(Border),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4)
            };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // header
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // body
            shell.Child = root;
            window.Content = shell;

            // ── Custom title bar ──────────────────────────────────────────
            var header = new Border
            {
                Background = new SolidColorBrush(HeaderBg),
                BorderBrush = new SolidColorBrush(Border),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(4, 4, 0, 0),
                Height = 32
            };
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = title,
                Foreground = new SolidColorBrush(Accent),
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            Grid.SetColumn(titleText, 0);
            headerGrid.Children.Add(titleText);

            var closeButton = new Button
            {
                Content = "✕",
                Width = 32,
                Height = 32,
                FontSize = 12,
                Foreground = new SolidColorBrush(Text),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            Grid.SetColumn(closeButton, 1);
            headerGrid.Children.Add(closeButton);

            header.Child = headerGrid;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // Drag the window by its header.
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ButtonState == MouseButtonState.Pressed)
                    window.DragMove();
            };

            // ── Body ──────────────────────────────────────────────────────
            var body = new Grid { Margin = new Thickness(16, 14, 16, 14) };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Text = message,
                Foreground = new SolidColorBrush(SubText),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(label, 0);
            body.Children.Add(label);

            var box = new TextBox
            {
                Text = defaultValue,
                Background = new SolidColorBrush(FieldBg),
                Foreground = new SolidColorBrush(Text),
                BorderBrush = new SolidColorBrush(Border),
                CaretBrush = new SolidColorBrush(Accent),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(box, 1);
            body.Children.Add(box);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var ok = new Button { Content = "確定", Width = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var cancel = new Button { Content = "取消", Width = 72, Padding = new Thickness(8, 4, 8, 4), IsCancel = true };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            Grid.SetRow(buttons, 2);
            body.Children.Add(buttons);

            Grid.SetRow(body, 1);
            root.Children.Add(body);

            // ── Behaviour ─────────────────────────────────────────────────
            string? result = null;
            ok.Click += (_, _) => { result = box.Text; window.DialogResult = true; };
            closeButton.Click += (_, _) => { window.DialogResult = false; };
            window.Loaded += (_, _) => { box.SelectAll(); box.Focus(); };

            return window.ShowDialog() == true ? result : null;
        }
    }
}
