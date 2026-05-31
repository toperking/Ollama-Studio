using System.Threading.Tasks;
using System.Windows;

namespace SplashScreenWindows
{
    public partial class SplashScreenCur : Window
    {
        private readonly TaskCompletionSource<bool> _tcs = new();

        public SplashScreenCur() => InitializeComponent();

        public void UpdateProgress(int value) =>
            Dispatcher.Invoke(() => ProgressBar.Value = value);

        public void Complete() => _tcs.TrySetResult(true);
        public Task WaitUntilCompletedAsync() => _tcs.Task;
    }
}
