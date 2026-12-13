using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileSearch.Application;

namespace SmartFileSearch.Desktop;

public sealed partial class App : Avalonia.Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var host = DesktopHost.Build(new SmartFileSearchOptions());
            try
            {
                desktop.MainWindow = CreateWindow(host);
                desktop.Exit += (_, _) => host.Dispose();
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static MainWindow CreateWindow(IHost host)
    {
        var viewModel = host.Services.GetRequiredService<MainWindowViewModel>();
        var platformTheme = Current?.PlatformSettings?.GetColorValues().ThemeVariant;
        viewModel.SetSystemTheme(platformTheme == PlatformThemeVariant.Dark ? ThemeVariant.Dark : ThemeVariant.Light);
        var window = new MainWindow { DataContext = viewModel };
        window.ConfigureShortcuts(viewModel.OpenSettingsCommand, viewModel.GoBackCommand);

        window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (window.IsVisible)
            {
                viewModel.InitializeCommand.Execute(null);
            }
        }, DispatcherPriority.Background);

        bool finishing = false;
        window.Closing += async (_, args) =>
        {
            if (finishing)
            {
                args.Cancel = true;
                return;
            }

            viewModel.CancelPendingWork();
            var pending = viewModel.FinishPendingWorkAsync();
            if (pending.IsCompleted)
            {
                return;
            }

            args.Cancel = true;
            finishing = true;
            window.IsEnabled = false;
            await pending;
            finishing = false;
            window.Close();
        };
        return window;
    }
}
