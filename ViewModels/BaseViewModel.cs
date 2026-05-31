using Microsoft.Extensions.DependencyInjection;
using Models.Public;
using PrameterDara;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;

namespace OllamaModelCreator.ViewModels
{
    public abstract class BaseViewModel : CommonBase
    {
        public abstract string ViewTitle { get; }
        public DispatcherTimer TimerWork = new();
        public object resultLock = new();
        protected readonly IDataService DataServices = default!;

        public BaseViewModel()
        {
            DataServices = App.ServiceProvider.GetService<IDataService>()!;
        }

        public ICommand UnloadedCommand => new RelayCommand<object>(Unloaded);
        public abstract void Unloaded(object parameter);

        public ICommand LoadedCommand => new RelayCommand<object>(Loaded);
        public abstract void Loaded(object parameter);

        public void TryCatch(Action<object> action, object? p = null, Action? HeaderAct = null, Action? EndAct = null)
        {
            HeaderAct?.Invoke();
            try { action.Invoke(p!); }
            catch (Exception ex) { Debug.WriteLine(ex); }
            finally { EndAct?.Invoke(); }
        }
    }
}
