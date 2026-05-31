using Microsoft.Extensions.DependencyInjection;
using PrameterDara;
using SplashScreenWindows;
using System.Windows;

namespace OllamaModelCreator
{
    public partial class App : Application
    {
        public static IServiceProvider ServiceProvider { get; private set; } = default!;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var splash = new SplashScreenCur();
            splash.Show();
            try
            {
                var services = new ServiceCollection();
                services.AddSingleton<IDataService, DataService>();
                ServiceProvider = services.BuildServiceProvider();

                await Task.Run(async () =>
                {
                    int total = 4, step = 0;
                    step = await Step(splash, step, total, () => Task.Delay(150));
                    step = await Step(splash, step, total, () => Task.Delay(200));
                    step = await Step(splash, step, total, () => Task.Delay(250));
                    step = await Step(splash, step, total, () => Task.Delay(300));
                    splash.Complete();
                });

                await splash.WaitUntilCompletedAsync();
                var main = new MainWindow();
                MainWindow = main;
                main.Show();
                splash.Close();
            }
            catch { }
        }

        private async Task<int> Step(SplashScreenCur s, int step, int total, Func<Task> act)
        {
            await act();
            s.UpdateProgress(++step * 100 / total);
            await Task.Delay(80);
            return step;
        }
    }
}
