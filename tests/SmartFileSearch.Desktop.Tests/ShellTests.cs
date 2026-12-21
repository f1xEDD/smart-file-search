using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Desktop.Resources;
using Xunit;
using static SmartFileSearch.Desktop.Tests.HeadlessFixture;

namespace SmartFileSearch.Desktop.Tests;

public sealed class ShellTests(HeadlessFixture fixture)
{
    private static readonly DateTimeOffset TestNow = new(2026, 6, 10, 15, 7, 0, TimeSpan.Zero);
    private const string LongDocumentName = "A synthetic document with a title long enough to overflow the fixed sidebar on one line.txt";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Dispose_TemporaryTestData_RemovesDirectoryAndItsContents()
    {
        string path;
        using (var data = new TestData())
        {
            path = data.Path;
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(path));
            File.WriteAllText(Path.Combine(path, "sample.txt"), "Synthetic document");
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    [Trait("AC", "AC-20")]
    public async Task Show_EmptyLibrary_OpensSidebarAndStartPageWithSolidFallback()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        await Settings(host).SaveAsync(new(Language: AppLanguage.En), Token);

        await WithWindowAsync(host, (window, viewModel) =>
        {
            Assert.True(window.IsVisible);
            Assert.True(Find<Border>(window, "Sidebar").IsEffectivelyVisible);
            Assert.True(Find<StackPanel>(window, "StartPage").IsEffectivelyVisible);
            Assert.Equal("Open a document", Find<TextBlock>(window, "StartTitle").Text);
            Assert.Equal("No documents yet.", viewModel.EmptyDocumentsText);
            Assert.Equal(data.Path, viewModel.DataDirectory);
            Assert.Equal(1280, window.Width);
            Assert.Equal(800, window.Height);
            Assert.Equal(960, window.MinWidth);
            Assert.Equal(600, window.MinHeight);
            Assert.Equal(WindowTransparencyLevel.None, window.ActualTransparencyLevel);
            Assert.DoesNotContain("glass", window.Classes);
            Assert.True(Avalonia.Application.Current!.TryGetResource("SideSolid", window.ActualThemeVariant, out var sideSolid));
            Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(sideSolid).Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(Find<Border>(window, "Sidebar").Background).Color);
            var filter = Find<TextBox>(window, "DocumentFilter");
            var placeholder = Assert.Single(filter.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Name == "PART_Placeholder");
            Assert.Equal("Filter documents", placeholder.Text);
            Assert.Equal(1, placeholder.Opacity);
            var add = Find<Button>(window, "AddDocument");
            Assert.Equal("New document", ToolTip.GetTip(add));
            Assert.Equal("New document", Avalonia.Automation.AutomationProperties.GetName(add));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Initialize_TransientFailure_RetryLoadsOnBackgroundThread()
    {
        using var data = new TestData();
        var initializer = new RetryInitializer();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<IAppInitializer>(initializer));
        await Settings(host).SaveAsync(new(Language: AppLanguage.En), Token);

        await WithWindowAsync(host, async (window, viewModel) =>
        {
            Assert.True(viewModel.IsLoading);
            await WaitForStartupAsync(viewModel, Token);
            Assert.True(viewModel.HasStartupError);
            Assert.False(viewModel.IsReady);
            var retry = Find<Button>(window, "Retry");
            Assert.True(retry.IsEffectivelyVisible);
            Assert.Equal("Retry", retry.Content);

            Click(window, retry);
            await viewModel.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            Assert.True(viewModel.IsReady);
            Assert.False(retry.IsEffectivelyVisible);
            Assert.Equal(2, initializer.Attempts);
            Assert.False(initializer.InvokedOnUiThread);
        }, waitForStartup: false);
    }

    [Fact]
    public async Task Close_WhileStartupIsPending_CancelsInitializationAndWaitsForCleanup()
    {
        using var data = new TestData();
        var initializer = new BlockingInitializer();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<IAppInitializer>(initializer));

        await WithWindowAsync(host, async (window, viewModel) =>
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.SetResult();
            try
            {
                await initializer.Started.Task.WaitAsync(WaitTimeout, Token);
                Assert.True(viewModel.IsLoading);
                window.Close();
                await initializer.Cancelled.Task.WaitAsync(WaitTimeout, Token);
                Assert.True(window.IsVisible);
                Assert.False(window.IsEnabled);
                Assert.False(closed.Task.IsCompleted);
            }
            finally
            {
                initializer.AllowCleanup.TrySetResult();
            }

            await closed.Task.WaitAsync(WaitTimeout, Token);
            Assert.False(window.IsVisible);
            Assert.False(viewModel.IsLoading);
            Assert.False(viewModel.HasStartupError);
        }, waitForStartup: false);
    }

    [Fact]
    public async Task Close_WhileSettingsAreSaving_WaitsForQueuedSaves()
    {
        using var data = new TestData();
        var settings = new BlockingSettingsStore();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<ISettingsStore>(settings));

        await WithWindowAsync(host, async (window, viewModel) =>
        {
            try
            {
                viewModel.SetLanguageCommand.Execute(AppLanguage.Ru);
                await settings.SaveStarted.Task.WaitAsync(WaitTimeout, Token);
                viewModel.SetThemeCommand.Execute(AppTheme.Dark);
                window.Close();
                Assert.True(window.IsVisible);
                Assert.False(window.IsEnabled);
            }
            finally
            {
                settings.AllowSave.TrySetResult();
            }
        });

        Assert.Equal([new(Language: AppLanguage.Ru), new(Language: AppLanguage.Ru, Theme: AppTheme.Dark)], settings.Saved);
    }

    [Fact]
    public async Task List_IndexedDocuments_ShowStatusesAndFilterByName()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path), services =>
        {
            services.AddSingleton<TimeProvider>(new FixedClock());
            services.AddSingleton<IDocumentFilePicker, TestDocumentPicker>();
        });
        await Settings(host).SaveAsync(new(Language: AppLanguage.En), Token);
        await SeedDocumentsAsync(host, data.Path, Token);

        await WithWindowAsync(host, (window, viewModel) =>
        {
            var list = Find<ListBox>(window, "DocumentList");
            var rows = Assert.IsAssignableFrom<IEnumerable<DocumentRow>>(list.ItemsSource).ToDictionary(row => row.Name);
            Assert.Equal(4, rows.Count);
            Assert.EndsWith(" B · indexed", rows["Field Notes.md"].Subtitle);
            Assert.Equal("File changed — reindex", rows["Revised.txt"].Subtitle);
            Assert.Equal("Indexing failed", rows["Empty.txt"].Subtitle);
            Assert.Equal("Source missing — index only", rows["Missing.txt"].Subtitle);
            Assert.Equal("3:07 PM", rows["Field Notes.md"].Timestamp);
            Assert.Equal("Yest.", rows["Revised.txt"].Timestamp);
            Assert.Equal("4/15", rows["Missing.txt"].Timestamp);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), block =>
                block.IsEffectivelyVisible && block.Text == "Source missing — index only");

            Find<TextBox>(window, "DocumentFilter").Text = "nOTES";
            Assert.Equal("Field Notes.md", Assert.Single(viewModel.VisibleDocuments).Name);
            list.SelectedIndex = 0;
            Assert.True(Find<DocumentView>(window, "DocumentPage").IsEffectivelyVisible);
            Assert.Equal("Field Notes.md", Find<TextBlock>(window, "ToolbarTitle").Text);
            Find<TextBox>(window, "DocumentFilter").Text = "no match";
            Assert.True(viewModel.NoVisibleDocuments);
            Assert.Equal("No documents match the filter.", viewModel.EmptyDocumentsText);
            Assert.True(viewModel.ShowDocument);
            Click(window, Find<Button>(window, "AddDocument"));
            Assert.True(viewModel.ShowDocument);
            Find<TextBox>(window, "DocumentFilter").Text = string.Empty;
            Click(window, Find<RadioButton>(window, "SidebarRussian"));
            var russianRows = viewModel.VisibleDocuments.ToDictionary(row => row.Name);
            Assert.Equal("15:07", russianRows["Field Notes.md"].Timestamp);
            Assert.Equal("Вчера", russianRows["Revised.txt"].Timestamp);
            Assert.Equal("15.04", russianRows["Missing.txt"].Timestamp);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Initialize_SavedSystemTheme_UsesInjectedOsTheme()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        await Settings(host).SaveAsync(new(Theme: AppTheme.System), Token);

        await WithWindowAsync(host, (window, viewModel) =>
        {
            Assert.Equal(ThemeVariant.Dark, viewModel.Theme);
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
            Assert.True(viewModel.IsDark);
            return Task.CompletedTask;
        }, beforeShow: viewModel => viewModel.SetSystemTheme(ThemeVariant.Dark));
        Assert.Equal(AppTheme.System, (await Settings(host).LoadAsync(Token)).Theme);
    }

    [Theory]
    [Trait("AC", "AC-16")]
    [InlineData("ru-RU", AppLanguage.Ru)]
    [InlineData("en-US", AppLanguage.En)]
    [InlineData("de-DE", AppLanguage.En)]
    public void ResolveSystemLanguage_SystemUiCulture_UsesRussianOrEnglish(string culture, AppLanguage expected) =>
        Assert.Equal(expected, LocalizedText.ResolveSystemLanguage(CultureInfo.GetCultureInfo(culture)));

    [Fact]
    [Trait("AC", "AC-16")]
    public async Task ChangeThemeAndLanguage_VisibleControls_UpdateAndPersist()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        await Settings(host).SaveAsync(new(Language: AppLanguage.En, Theme: AppTheme.Light), Token);

        await WithWindowAsync(host, (window, viewModel) =>
        {
            Click(window, Find<RadioButton>(window, "SidebarRussian"));
            Assert.Equal("Откройте документ", Find<TextBlock>(window, "StartTitle").Text);
            Assert.True(Find<RadioButton>(window, "SidebarRussian").IsChecked);
            OpenSettingsWithKeyboard(window);
            var settings = Find<SettingsView>(window, "SettingsPage");
            Assert.True(settings.IsEffectivelyVisible);
            var dark = Find<RadioButton>(settings, "SetThemeDark");
            Assert.Equal("Тёмная", dark.Content);
            Click(window, dark);
            Assert.True(dark.IsChecked);
            Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);

            var focus = Find<RadioButton>(settings, "SetThemeLight");
            Assert.True(focus.Focus(NavigationMethod.Tab));
            Assert.True(focus.IsKeyboardFocusWithin);
            Assert.NotNull(focus.FocusAdorner);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.True(viewModel.ShowStart);
            return Task.CompletedTask;
        });

        using var restarted = DesktopHost.Build(new(data.Path));
        var saved = await Settings(restarted).LoadAsync(Token);
        Assert.Equal(AppLanguage.Ru, saved.Language);
        Assert.Equal(AppTheme.Dark, saved.Theme);
    }

    [Fact]
    public async Task Save_MultipleSettingsAndHistoryOff_RoundTripsThroughNewHost()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path));
        var history = host.Services.GetRequiredService<IQueryHistory>();
        for (int i = 0; i < 10; i++)
        {
            await history.AddAsync(new QueryHistoryItem($"query {i}", SearchMode.Smart, null,
                DateTimeOffset.UnixEpoch.AddSeconds(i)), Token);
        }

        await WithWindowAsync(host, (window, viewModel) =>
        {
            var recent = Find<StackPanel>(window, "RecentSearches");
            Assert.True(recent.IsEffectivelyVisible);
            Assert.Equal(8, viewModel.RecentQueries.Count);
            Assert.Equal("query 9", viewModel.RecentQueries[0].Query);
            Assert.Equal("query 2", viewModel.RecentQueries[^1].Query);
            Click(window, Find<Button>(window, "OpenSettings"));
            var settings = Find<SettingsView>(window, "SettingsPage");
            Click(window, Find<RadioButton>(settings, "SetModeExact"));
            Click(window, Find<RadioButton>(settings, "SetSensitivityHigh"));
            Click(window, Find<RadioButton>(settings, "SetResults50"));
            Assert.True(Find<RadioButton>(settings, "SetAnswerDetailed").IsChecked);
            var brief = Find<RadioButton>(settings, "SetAnswerBrief");
            Assert.Equal(viewModel.Text["AnswerBrief"], brief.Content);
            brief.Command!.Execute(brief.CommandParameter);
            Assert.True(brief.IsChecked);
            Find<ToggleSwitch>(settings, "SaveHistory").IsChecked = false;
            Assert.False(recent.IsEffectivelyVisible);
            return Task.CompletedTask;
        });

        using var restarted = DesktopHost.Build(new(data.Path));
        Assert.Equal(new AppSettings(DefaultMode: SearchMode.Exact, DefaultSensitivity: SearchSensitivity.High,
            MaxResults: 50, HistoryEnabled: false, AnswerLength: AnswerLength.Brief), await Settings(restarted).LoadAsync(Token));
        Assert.Equal(10, (await history.ListAsync(Token)).Length);
        await WithWindowAsync(restarted, (window, _) =>
        {
            Assert.False(Find<StackPanel>(window, "RecentSearches").IsEffectivelyVisible);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ClearHistory_ConfirmationAndFolderAction_UseLocalServices()
    {
        using var data = new TestData();
        var launcher = new RecordingFolderLauncher();
        string userDirectory = Path.Combine(data.Path, "dictionaries", "user");
        Directory.CreateDirectory(userDirectory);
        await File.WriteAllTextAsync(Path.Combine(userDirectory, "custom.json"),
            """{"calibration":["measurement"],"inspection":[]}""", Token);
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<IFolderLauncher>(launcher));
        await Settings(host).SaveAsync(new(Language: AppLanguage.En), Token);
        var history = host.Services.GetRequiredService<IQueryHistory>();
        await history.AddAsync(new QueryHistoryItem("calibration", SearchMode.Smart, null, DateTimeOffset.UnixEpoch), Token);

        await WithWindowAsync(host, async (window, viewModel) =>
        {
            viewModel.OpenSettingsCommand.Execute(null);
            var settings = Find<SettingsView>(window, "SettingsPage");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(settings.GetVisualDescendants().OfType<TextBlock>(), row =>
                row.Text == "custom.json, entry 2 · Empty term (inspection)");
            var openFolder = Find<Button>(settings, "OpenDictionaries");
            openFolder.Command!.Execute(null);
            await viewModel.FinishPendingWorkAsync().WaitAsync(WaitTimeout, Token);
            Assert.Equal(userDirectory, launcher.Path);

            viewModel.AskClearCommand.Execute(null);
            Assert.True(Find<Button>(settings, "ConfirmClear").IsEffectivelyVisible);
            viewModel.CancelClearCommand.Execute(null);
            Assert.Single(await history.ListAsync(Token));
            viewModel.AskClearCommand.Execute(null);
            await viewModel.ClearHistoryCommand.ExecuteAsync(null);
            Assert.Empty(await history.ListAsync(Token));
            Assert.True(viewModel.NoRecentQueries);
        });
    }

    [Fact]
    public async Task ShowStatus_FolderFailure_CanBeDismissedAndClearsOnNavigation()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<IFolderLauncher, FailingFolderLauncher>());
        await Settings(host).SaveAsync(new(Language: AppLanguage.En), Token);

        await WithWindowAsync(host, async (window, viewModel) =>
        {
            var banner = Find<Border>(window, "StatusBanner");
            var dismiss = Find<Button>(window, "DismissStatus");
            OpenSettingsWithKeyboard(window);
            await viewModel.OpenDictionariesCommand.ExecuteAsync(null);
            Assert.True(banner.IsEffectivelyVisible);
            Assert.Equal("Couldn’t open the dictionaries folder.", viewModel.StatusMessage);
            Assert.Equal("Dismiss message", ToolTip.GetTip(dismiss));
            Assert.Equal("Dismiss message", AutomationProperties.GetName(dismiss));

            Click(window, Find<RadioButton>(window, "SidebarRussian"));
            Assert.True(banner.IsEffectivelyVisible);
            Assert.Equal("Закрыть сообщение", ToolTip.GetTip(dismiss));
            Assert.Equal("Закрыть сообщение", AutomationProperties.GetName(dismiss));
            Click(window, dismiss);
            Assert.Null(viewModel.StatusKey);
            Assert.False(banner.IsEffectivelyVisible);

            await viewModel.OpenDictionariesCommand.ExecuteAsync(null);
            Assert.True(banner.IsEffectivelyVisible);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.True(viewModel.ShowStart);
            Assert.Null(viewModel.StatusKey);
            Assert.False(banner.IsEffectivelyVisible);
        });
    }

    [Theory]
    [InlineData(AppLanguage.Ru)]
    [InlineData(AppLanguage.En)]
    public async Task Layout_MinimumWindowWidth_FitsSettingsAndKeepsSidebarAndToolbarTextVisible(AppLanguage language)
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<TimeProvider>(new FixedClock()));
        await Settings(host).SaveAsync(new(Language: language), Token);
        string path = Path.Combine(data.Path, LongDocumentName);
        await File.WriteAllTextAsync(path, "A synthetic report describes a calibration check.", Token);
        var result = await host.Services.GetRequiredService<IDocumentService>().OpenOrIndexAsync(path, new(), null, Token);
        Assert.Equal(IndexingStatus.Indexed, result.Status);

        await WithWindowAsync(host, (window, viewModel) =>
        {
            window.Width = 960;
            window.Height = 600;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(960, window.ClientSize.Width);
            var sidebar = Find<Border>(window, "Sidebar");
            var toolbar = Find<Border>(window, "Toolbar");
            AssertUntrimmedText(sidebar);
            AssertUntrimmedText(toolbar);

            var list = Find<ListBox>(window, "DocumentList");
            list.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewModel.ShowDocument);
            AssertUntrimmedText(sidebar);
            AssertUntrimmedText(toolbar);
            var row = Assert.Single(viewModel.VisibleDocuments);
            var labels = sidebar.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible).ToArray();
            var name = Assert.Single(labels, block => block.Text == row.Name);
            var subtitle = Assert.Single(labels, block => block.Text == row.Subtitle);
            foreach (var label in new[] { name, subtitle })
            {
                Assert.Equal(TextWrapping.NoWrap, label.TextWrapping);
                Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
                Assert.Single(label.TextLayout.TextLines);
            }
            Assert.True(Assert.Single(name.TextLayout.TextLines).HasCollapsed);

            OpenSettingsWithKeyboard(window);
            var scroll = Find<ScrollViewer>(Find<SettingsView>(window, "SettingsPage"), "SettingsScroll");
            Assert.True(scroll.IsEffectivelyVisible);
            var content = Assert.IsType<StackPanel>(scroll.Content);
            Assert.True(content.DesiredSize.Width > 0);
            Assert.True(content.DesiredSize.Width <= scroll.Viewport.Width + 0.5,
                $"Settings require {content.DesiredSize.Width:F2}px in a {scroll.Viewport.Width:F2}px viewport.");
            AssertUntrimmedText(sidebar);
            AssertUntrimmedText(toolbar);
            Assert.Equal(10, viewModel.Shortcuts.Count);
            Assert.Contains(viewModel.Shortcuts, entry => entry.Detail == (OperatingSystem.IsMacOS() ? "⌘," : "Ctrl+,"));
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(AppTheme.Light)]
    [InlineData(AppTheme.Dark)]
    public async Task Focus_KeyboardOnSelectedDocument_UsesWhiteTwoPixelRing(AppTheme theme)
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<TimeProvider>(new FixedClock()));
        await Settings(host).SaveAsync(new(Language: AppLanguage.En, Theme: theme), Token);
        await SeedDocumentsAsync(host, data.Path, Token);

        await WithWindowAsync(host, (window, _) =>
        {
            var list = Find<ListBox>(window, "DocumentList");
            list.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            var row = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
            Assert.True(row.IsSelected);
            Assert.True(row.Focus(NavigationMethod.Tab));
            Dispatcher.UIThread.RunJobs();
            AssertFocusRing(window, row, Colors.White);

            var filter = Find<TextBox>(window, "DocumentFilter");
            Assert.True(filter.Focus(NavigationMethod.Tab));
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.TryFindResource("Accent", window.ActualThemeVariant, out var expected));
            AssertFocusRing(window, filter, Assert.IsAssignableFrom<ISolidColorBrush>(expected).Color);
            return Task.CompletedTask;
        });
    }

    [Fact]
    [Trait("AC", "AC-20")]
    public async Task Render_ThreePagesInBothLanguagesAndThemes_CapturesSkiaFrames()
    {
        using var data = new TestData();
        using var host = DesktopHost.Build(new(data.Path), services => services.AddSingleton<TimeProvider>(new FixedClock()));
        await SeedDocumentsAsync(host, data.Path, Token);
        var history = host.Services.GetRequiredService<IQueryHistory>();
        await history.AddAsync(new QueryHistoryItem("inspection checklist", SearchMode.Exact, null,
            DateTimeOffset.UnixEpoch), Token);
        await history.AddAsync(new QueryHistoryItem("журнал калибровки", SearchMode.Smart, null,
            DateTimeOffset.UnixEpoch.AddMinutes(1)), Token);
        var folder = Path.Combine(TestData.RepositoryRoot, "artifacts", "t15-screenshots");
        Directory.CreateDirectory(folder);
        await WithWindowAsync(host, (window, viewModel) =>
        {
            foreach (var (theme, themeName) in new[] { (AppTheme.Light, "light"), (AppTheme.Dark, "dark") })
            {
                viewModel.SetThemeCommand.Execute(theme);
                foreach (var (language, languageName) in new[] { (AppLanguage.Ru, "ru"), (AppLanguage.En, "en") })
                {
                    viewModel.SetLanguageCommand.Execute(language);
                    viewModel.OpenStartCommand.Execute(null);
                    SaveScreenshot(window, Path.Combine(folder, $"start-{themeName}-{languageName}.png"));
                    var list = Find<ListBox>(window, "DocumentList");
                    list.SelectedItem = viewModel.VisibleDocuments.Single(row => row.Name == "Field Notes.md");
                    Assert.True(viewModel.ShowDocument);
                    SaveScreenshot(window, Path.Combine(folder, $"document-{themeName}-{languageName}.png"));
                    viewModel.OpenSettingsCommand.Execute(null);
                    SaveScreenshot(window, Path.Combine(folder, $"settings-{themeName}-{languageName}.png"));
                }
            }

            return Task.CompletedTask;
        });
    }

    private Task WithWindowAsync(IHost host, Func<MainWindow, MainWindowViewModel, Task> action,
        Action<MainWindowViewModel>? beforeShow = null, bool waitForStartup = true) =>
        fixture.RunInWindowAsync(host, action, beforeShow, waitForStartup, Token);

    private static T Find<T>(Control root, string name) where T : Control =>
        Assert.IsType<T>(root.FindControl<T>(name));

    private static void AssertUntrimmedText(Control region)
    {
        var labels = region.GetVisualDescendants().OfType<TextBlock>().Where(block =>
            block.IsEffectivelyVisible && !string.IsNullOrEmpty(block.Text)).ToArray();
        Assert.NotEmpty(labels);
        Assert.All(labels.Where(label => !label.Classes.Contains("ellipsize")), label => Assert.All(label.TextLayout.TextLines, line =>
            Assert.True(!line.HasCollapsed && line.WidthIncludingTrailingWhitespace <= label.Bounds.Width + 0.5,
                $"{region.Name}: '{label.Text}' requires {line.WidthIncludingTrailingWhitespace:F2}px in {label.Bounds.Width:F2}px.")));
    }

    private static void AssertFocusRing(Window window, Control focused, Color color)
    {
        var ring = Assert.Single(window.GetVisualDescendants().OfType<Border>(), border =>
            ReferenceEquals(AdornerLayer.GetAdornedElement(border), focused));
        Assert.Equal(new Thickness(2), ring.BorderThickness);
        Assert.Equal(color, Assert.IsAssignableFrom<ISolidColorBrush>(ring.BorderBrush).Color);
    }

    private static void Click(Window window, Button button)
    {
        Dispatcher.UIThread.RunJobs();
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.NotNull(center);
        window.MouseDown(center.Value, MouseButton.Left);
        window.MouseUp(center.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void OpenSettingsWithKeyboard(Window window)
    {
        var modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        window.KeyPress(Key.OemComma, modifier, PhysicalKey.Comma, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveScreenshot(Window window, string path)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Assert.Equal(new PixelSize(1280, 800), frame.PixelSize);
        frame.Save(path, PngBitmapEncoderOptions.Default);
    }

    private static ISettingsStore Settings(IHost host) => host.Services.GetRequiredService<ISettingsStore>();

    private static async Task SeedDocumentsAsync(IHost host, string root, CancellationToken cancellationToken)
    {
        var documents = host.Services.GetRequiredService<IDocumentService>();
        var library = host.Services.GetRequiredService<IDocumentLibrary>();
        foreach (var (name, content) in new[]
        {
            ("Field Notes.md", "# Field Notes\n\nThe calibration log records a successful measurement."),
            ("Revised.txt", "A synthetic report describes an earlier experiment."),
            ("Missing.txt", "The inspection checklist lists required safeguards."),
            ("Empty.txt", " ")
        })
        {
            string path = Path.Combine(root, name);
            await File.WriteAllTextAsync(path, content, cancellationToken);
            var result = await documents.OpenOrIndexAsync(path, new(), null, cancellationToken);
            Assert.Equal(name == "Empty.txt" ? IndexingStatus.Failed : IndexingStatus.Indexed, result.Status);
            if (name != "Empty.txt")
            {
                var indexedAt = name switch
                {
                    "Missing.txt" => new DateTimeOffset(2025, 4, 15, 12, 0, 0, TimeSpan.Zero),
                    "Revised.txt" => TestNow.AddDays(-1),
                    _ => TestNow
                };
                await library.UpdateAsync(Assert.IsType<DocumentRecord>(result.Document) with
                {
                    IndexedAtUtc = indexedAt
                }, cancellationToken);
            }
        }

        string revised = Path.Combine(root, "Revised.txt");
        await File.AppendAllTextAsync(revised, " A new measurement was added.", cancellationToken);
        Assert.Equal(IndexState.Stale, (await library.OpenAsync(revised, null, cancellationToken)).IndexState);
        File.Delete(Path.Combine(root, "Missing.txt"));
    }

    private sealed class RetryInitializer : IAppInitializer
    {
        public int Attempts { get; private set; }
        public bool InvokedOnUiThread { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            InvokedOnUiThread |= Dispatcher.UIThread.CheckAccess();
            return ++Attempts == 1 ? Task.FromException(new IOException("Synthetic startup failure.")) : Task.CompletedTask;
        }
    }

    private sealed class BlockingInitializer : IAppInitializer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            Started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.SetResult();
                await AllowCleanup.Task;
                throw;
            }
        }
    }

    private sealed class BlockingSettingsStore : ISettingsStore
    {
        public event EventHandler<AppSettings>? Changed;

        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<AppSettings> Saved { get; } = [];

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new AppSettings(Language: AppLanguage.En));

        public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            SaveStarted.TrySetResult();
            await AllowSave.Task.WaitAsync(cancellationToken);
            Saved.Add(settings);
            Changed?.Invoke(this, settings);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => TestNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FailingFolderLauncher : IFolderLauncher
    {
        public Task OpenAsync(string path, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("Synthetic launcher failure."));
    }

    private sealed class RecordingFolderLauncher : IFolderLauncher
    {
        public string? Path { get; private set; }

        public Task OpenAsync(string path, CancellationToken cancellationToken)
        {
            Path = path;
            return Task.CompletedTask;
        }
    }
}
