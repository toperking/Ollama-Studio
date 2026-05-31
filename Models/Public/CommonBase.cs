using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace Models.Public
{
    public class CommonBase : INotifyPropertyChanged
    {
        protected DispatcherTimer UpdateTimeUI(Action<object> uiAction, object? obj = null, int milliseSeconds = 1000)
        {
            var timerUI = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseSeconds) };
            timerUI.Tick += (s, e) => uiAction(obj!);
            timerUI.Start();
            return timerUI;
        }

        public static void UpdateUI(Action action)
        {
            if (System.Windows.Application.Current == null) return;
            if (System.Windows.Application.Current.Dispatcher.CheckAccess()) action();
            else System.Windows.Application.Current.Dispatcher.Invoke(action);
        }

        public static void UpdateBeginUI(Action action)
        {
            if (System.Windows.Application.Current == null) return;
            if (System.Windows.Application.Current.Dispatcher.CheckAccess()) action();
            else System.Windows.Application.Current.Dispatcher.BeginInvoke(action);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = null!)
        {
            if (Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        public void OnPropertyChanged([CallerMemberName] string propertyName = null!)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
