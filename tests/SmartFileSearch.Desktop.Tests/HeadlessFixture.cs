using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Extensions.Hosting;
using Xunit;

[assembly: AssemblyFixture(typeof(SmartFileSearch.Desktop.Tests.HeadlessFixture))]

namespace SmartFileSearch.Desktop.Tests;

public sealed class HeadlessFixture : IAsyncDisposable
{
    internal static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    public HeadlessUnitTestSession Session { get; } =
        HeadlessUnitTestSession.StartNew(typeof(HeadlessApp), AvaloniaTestIsolationLevel.PerAssembly);

    public ValueTask DisposeAsync() => Session.DisposeAsync();

    internal Task RunInWindowAsync(IHost host, Func<MainWindow, MainWindowViewModel, Task> test,
        Action<MainWindowViewModel>? beforeShow = null, bool waitForStartup = true,
        CancellationToken cancellationToken = default) => Session.Dispatch(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = App.CreateWindow(host);
        var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
        beforeShow?.Invoke(viewModel);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.SetResult();
        window.Show();
        try
        {
            if (waitForStartup)
            {
                await WaitForStartupAsync(viewModel, cancellationToken);
                Assert.True(viewModel.IsReady);
                Dispatcher.UIThread.RunJobs();
            }

            await test(window, viewModel);
        }
        finally
        {
            await CloseAsync(window, viewModel, closed.Task);
        }

        return true;
    }, CancellationToken.None);

    internal static async Task WaitForStartupAsync(MainWindowViewModel viewModel, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.RunJobs();
        await Assert.IsAssignableFrom<Task>(viewModel.InitializeCommand.ExecutionTask).WaitAsync(WaitTimeout, cancellationToken);
    }

    private static async Task CloseAsync(MainWindow window, MainWindowViewModel viewModel, Task closed)
    {
        try
        {
            if (!closed.IsCompleted)
            {
                window.Close();
            }

            await closed.WaitAsync(WaitTimeout);
        }
        finally
        {
            // Keep the host and its files alive until in-flight operations have released them, even on timeout.
            await viewModel.FinishPendingWorkAsync();
        }
    }

    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
            .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
    }
}
