using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileSearch.Application;

namespace SmartFileSearch.Desktop;

public static class DesktopHost
{
    public static IHost Build(SmartFileSearchOptions options, Action<IServiceCollection>? configureServices = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ApplicationName = typeof(App).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            DisableDefaults = true
        });
        builder.Services.AddSmartFileSearch(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IFolderLauncher, FolderLauncher>();
        builder.Services.AddSingleton<IDocumentFilePicker, DocumentFilePicker>();
        builder.Services.AddSingleton<ISourceLauncher, SourceLauncher>();
        builder.Services.AddSingleton<MainWindowViewModel>();
        configureServices?.Invoke(builder.Services);
        return builder.Build();
    }
}

public interface IFolderLauncher
{
    Task OpenAsync(string path, CancellationToken cancellationToken);
}

internal sealed class FolderLauncher : IFolderLauncher
{
    public Task OpenAsync(string path, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(path);
            var startInfo = new ProcessStartInfo { UseShellExecute = OperatingSystem.IsWindows() };
            if (OperatingSystem.IsWindows())
            {
                startInfo.FileName = path;
            }
            else
            {
                startInfo.FileName = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
                startInfo.ArgumentList.Add(path);
            }

            using var process = Process.Start(startInfo);
        }, cancellationToken);
}
