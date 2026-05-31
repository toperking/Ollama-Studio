using OllamaModelCreator.Models;
using OllamaModelCreator.ViewModels;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;

namespace OllamaModelCreator.View
{
    public partial class ChatView : UserControl
    {
        private ChatViewModel? _vm;
        private bool _scrollQueued;
        private double _terminalRowHeight = 220;

        public ChatView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            Loaded += (_, _) =>
            {
                if (DataContext is ChatViewModel vm)
                    vm.Loaded(null!);
            };
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_vm != null)
            {
                _vm.Messages.CollectionChanged -= OnMessagesChanged;
                _vm.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _vm = e.NewValue as ChatViewModel;

            if (_vm != null)
            {
                _vm.Messages.CollectionChanged += OnMessagesChanged;
                _vm.PropertyChanged += OnViewModelPropertyChanged;
            }
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChatViewModel.TerminalOutput))
                ScrollTerminalToBottom();
            else if (e.PropertyName == nameof(ChatViewModel.IsTerminalVisible))
                Dispatcher.BeginInvoke(UpdateTerminalRows);
        }

        private void UpdateTerminalRows()
        {
            if (_vm == null) return;
            var splitterRow = RootGrid.RowDefinitions[1];
            var terminalRow = RootGrid.RowDefinitions[2];

            if (_vm.IsTerminalVisible)
            {
                splitterRow.Height = new GridLength(5);
                terminalRow.Height = new GridLength(_terminalRowHeight);
            }
            else
            {
                var current = terminalRow.Height.Value;
                if (current > 0) _terminalRowHeight = current;
                splitterRow.Height = new GridLength(0);
                terminalRow.Height = new GridLength(0);
            }
        }

        private void ScrollTerminalToBottom()
        {
            Dispatcher.BeginInvoke(() => TerminalScroll?.ScrollToBottom());
        }

        private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            ScrollToBottom();
            if (e.NewItems == null) return;
            foreach (ChatMessage msg in e.NewItems)
                msg.PropertyChanged += OnMessageContentChanged;
        }

        private void OnMessageContentChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChatMessage.Content))
                ScrollToBottom();
        }

        private void ScrollToBottom()
        {
            if (_scrollQueued) return;
            _scrollQueued = true;

            Dispatcher.BeginInvoke(async () =>
            {
                await System.Threading.Tasks.Task.Delay(33);
                MsgScroll.ScrollToBottom();
                _scrollQueued = false;
            });
        }

        private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Return)
                return;

            if (Keyboard.Modifiers == ModifierKeys.Shift && sender is TextBox textBox)
            {
                var caret = textBox.CaretIndex;
                textBox.Text = textBox.Text.Insert(caret, System.Environment.NewLine);
                textBox.CaretIndex = caret + System.Environment.NewLine.Length;
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_vm?.CanSend == true)
                {
                    _vm.SendCommand.Execute(null);
                    e.Handled = true;
                }
            }
        }

        private void WorkspaceTree_SelectedItemChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
        {
            if (_vm != null && e.NewValue is CodeFileNode node)
                _vm.OpenWorkspaceNode(node);
        }

        private void WorkspaceTreeItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is TreeViewItem item)
            {
                item.IsSelected = true;
                item.Focus();
                e.Handled = true;
            }
        }

        private void TerminalInputBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_vm?.RunTerminalInputCommand.CanExecute(null) == true)
                    _vm.RunTerminalInputCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_vm != null)
                    _vm.TerminalInput = _vm.NavigateTerminalHistory(1);
                if (sender is TextBox tb)
                    tb.CaretIndex = tb.Text.Length;
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (_vm != null)
                    _vm.TerminalInput = _vm.NavigateTerminalHistory(-1);
                if (sender is TextBox tb)
                    tb.CaretIndex = tb.Text.Length;
                e.Handled = true;
                return;
            }

            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_vm?.KillTerminalCommand.CanExecute(null) == true)
                    _vm.KillTerminalCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_vm?.ClearTerminalOutputCommand.CanExecute(null) == true)
                    _vm.ClearTerminalOutputCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
