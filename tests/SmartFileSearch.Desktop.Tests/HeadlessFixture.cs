using Avalonia;
using Avalonia.Headless;
using Xunit;

[assembly: AssemblyFixture(typeof(SmartFileSearch.Desktop.Tests.HeadlessFixture))]

namespace SmartFileSearch.Desktop.Tests;

public sealed class HeadlessFixture : IAsyncDisposable
{
    public HeadlessUnitTestSession Session { get; } =
        HeadlessUnitTestSession.StartNew(typeof(HeadlessApp), AvaloniaTestIsolationLevel.PerAssembly);

    public ValueTask DisposeAsync() => Session.DisposeAsync();

    public static class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
            .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
    }
}
