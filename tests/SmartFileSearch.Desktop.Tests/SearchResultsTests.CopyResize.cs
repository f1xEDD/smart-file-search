using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application.Answers;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Answers;
using Xunit;
using Format = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Fact]
    public async Task AnswerHeight_LegacySettingsAndResize_RestoresClampsAndResets()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var search = new FakeSearch();
        var answers = new FakeAnswers { Result = Final(AnswerOutcome.Completed) with { Text = "Calibration" } };
        using var host = CreateHost(data, source, search, configure: s => s.AddSingleton<IAnswerService>(answers));
        var store = host.Services.GetRequiredService<ISettingsStore>();
        await File.WriteAllTextAsync(Path.Combine(data.Path, "settings.json"), """{"schemaVersion":1,"maxResults":50}""", Token);
        var legacy = await store.LoadAsync(Token);
        Assert.Equal(184, legacy.AnswerHeight);
        Assert.Equal(50, legacy.MaxResults);
        await InWindowAsync(host, async (window, vm) =>
        {
            SelectFirst(vm);
            var view = ResultsView(window);
            var splitter = Find<Border>(view, "AnswerSplitter");
            var block = Find<Border>(view, "AnswerBlock");
            Assert.False(splitter.IsVisible);
            await ShowResultsAsync(vm, search, Success(NewResult("Calibration")));
            Dispatcher.UIThread.RunJobs();
            Assert.True(splitter.IsVisible);
            Assert.Equal("Answer height", AutomationProperties.GetName(splitter));
            var peer = ControlAutomationPeer.CreatePeerForElement(splitter);
            Assert.NotNull(peer);
            Assert.True(peer.IsControlElement());
            Assert.Equal("Answer height", peer.GetName());
            Assert.Equal(AutomationControlType.Separator, peer.GetAutomationControlType());
            Assert.Equal(208, block.MaxHeight);
            Assert.InRange(block.Bounds.Height, 1, 183);
            Assert.True(splitter.Focus());
            Press(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(216, block.MaxHeight);
            await vm.FinishPendingWorkAsync();
            Assert.Equal(216, (await store.LoadAsync(Token)).AnswerHeight);
            Drag(-400);
            Assert.Equal(80, block.MaxHeight);
            Drag(600);
            Assert.Equal(Math.Floor(view.Bounds.Height * .6), block.MaxHeight);
            var point = Center(splitter, window) + new Vector(30, 0);
            for (int i = 0; i < 2; i++)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            await vm.FinishPendingWorkAsync();
            Assert.Equal(184, block.MaxHeight);
            Assert.Equal(184, (await store.LoadAsync(Token)).AnswerHeight);
            vm.AnswerHeight = 1200;
            Dispatcher.UIThread.RunJobs();
            var click = Center(splitter, window);
            window.MouseDown(click, MouseButton.Left);
            window.MouseUp(click, MouseButton.Left);
            Assert.Equal(1200, vm.AnswerHeight);
            Assert.True(splitter.Focus());
            Press(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(1192, vm.AnswerHeight);
            vm.QueryText = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.False(splitter.IsVisible);

            void Drag(int dy)
            {
                Dispatcher.UIThread.RunJobs();
                var from = Center(splitter, window) + new Vector(dy < 0 ? -30 : -60, 0);
                var to = from + new Vector(0, dy);
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                window.MouseUp(to, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
        }, new(Language: AppLanguage.En, AnswerHeight: 208));
    }

    [Fact]
    public async Task Copy_MultipleCitations_CopiesExactBodySlice()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var search = new FakeSearch();
        var result = NewResult("Calibration");
        var answers = new FakeAnswers
        {
            Result = Final(AnswerOutcome.Completed) with
            {
                Text = "abc [1] def [12] ghi", Citations = [new(1, result), new(12, result)]
            }
        };
        using var host = CreateHost(data, source, search, configure: s => s.AddSingleton<IAnswerService>(answers));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(result));
            Dispatcher.UIThread.RunJobs();
            var body = Find<AnswerBody>(ResultsView(window), "AnswerTextBody");
            var menu = Assert.IsType<ContextMenu>(body.ContextMenu);
            menu.Open(body);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Assert.IsType<MenuItem>(menu.Items[0]).IsEnabled);
            menu.Close();
            Assert.True(body.Focus());
            // Layout text is "abc # def # ghi", with one position per citation.
            body.SelectionStart = 2;
            body.SelectionEnd = 13;
            Press(window, Key.C, PhysicalKey.C, Modifier);
            Assert.Equal("c [1] def [12] g", await window.Clipboard!.TryGetTextAsync());
            body.SelectionStart = 11;
            body.SelectionEnd = 8;
            InvokeCopy(body);
            Assert.Equal("f [12]", await window.Clipboard!.TryGetTextAsync());
        });
    }

    [Fact]
    public async Task Copy_AnswerPreviewAndCard_PreservesCitationAndCardClicks()
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data, "Регламент.txt");
        var search = new FakeSearch();
        var first = NewResult("Перед началом смены проверьте датчик.", highlights: [new(0, 5)]);
        var second = NewResult("Внесите результаты проверки в журнал.", 1);
        var answers = new FakeAnswers
        {
            Result = Final(AnswerOutcome.Completed) with
            {
                Text = "Проверьте датчик перед началом смены [1].\n\n" +
                    "Сравните показания с контрольным значением. Запишите время проверки и номер прибора.\n\n" +
                    "При отклонении повторите измерение и сообщите результат руководителю смены.",
                Citations = [new(1, first)]
            }
        };
        using var host = CreateHost(data, source, search, configure: s => s.AddSingleton<IAnswerService>(answers));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(first, second), "Как проверить датчик?");
            var view = ResultsView(window);
            var body = Find<AnswerBody>(view, "AnswerTextBody");
            Dispatcher.UIThread.RunJobs();
            var start = body.TranslatePoint(new Point(1, 8), window)!.Value;
            window.MouseMove(start);
            Assert.Same(body, window.InputHitTest(start));
            window.MouseDown(start, MouseButton.Left);
            Assert.True(body.IsFocused);
            window.MouseMove(start + new Vector(76, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(start + new Vector(76, 0), MouseButton.Left);
            Assert.NotEmpty(body.SelectedText);
            Assert.NotEmpty(body.Body);
            Press(window, Key.C, PhysicalKey.C, Modifier);
            Assert.Equal(body.SelectedText, await window.Clipboard!.TryGetTextAsync());
            var citation = Assert.Single(body.GetVisualDescendants().OfType<Button>());
            Dispatcher.UIThread.RunJobs();
            var hit = window.InputHitTest(Center(citation, window)) as Control;
            Assert.True(hit == citation || hit?.FindAncestorOfType<Button>() == citation,
                $"Hit {hit} at {Center(citation, window)}, button {citation.Bounds}, body {body.Bounds}");
            window.MouseMove(Center(citation, window));
            Click(window, citation);
            Assert.NotNull(vm.OpenAnswerCitationCommand.ExecutionTask);
            await vm.FinishPendingWorkAsync();
            Assert.Same(first, vm.SelectedResult?.Result);
            var preview = Find<HighlightedText>(view, "PreviewText");
            await CheckSelectionAsync(window, preview, "Перед");
            var item = Assert.IsType<ListBoxItem>(view.ResultsList.ContainerFromIndex(1));
            var card = Assert.Single(item.GetVisualDescendants().OfType<Border>(), b => b.ContextMenu is not null);
            var point = Center(card.GetVisualDescendants().OfType<HighlightedText>().Single(), window);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Same(second, vm.SelectedResult?.Result);
            Assert.True(item.Focus());
            Press(window, Key.C, PhysicalKey.C, Modifier);
            string expected = string.Join(Environment.NewLine, second.Text, "", $"Регламент.txt · {vm.Results[1].Location}");
            Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());
            string directory = Directory.CreateDirectory(Path.Combine(TestData.RepositoryRoot, "artifacts", "t27", "screenshots")).FullName;
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                vm.SetThemeCommand.Execute(theme);
                await vm.FinishPendingWorkAsync();
                Dispatcher.UIThread.RunJobs();
                Capture("answer");
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                var menu = card.ContextMenu!;
                Assert.True(menu.IsOpen);
                var copy = Assert.IsType<MenuItem>(menu.Items[0]);
                Assert.Equal("Копировать фрагмент", copy.Header);
                Capture("menu");
                await window.Clipboard!.SetTextAsync("sentinel");
                copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                Assert.Equal(expected, await window.Clipboard!.TryGetTextAsync());

                void Capture(string state)
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    Assert.Equal(1280, frame.PixelSize.Width);
                    frame.Save(Path.Combine(directory, $"{state}-{theme}-ru.png"), PngBitmapEncoderOptions.Default);
                }
            }
        }, new(Language: AppLanguage.Ru, AnswerHeight: 245));
    }

    [Theory]
    [InlineData(Format.Txt)]
    [InlineData(Format.Markdown)]
    [InlineData(Format.Docx)]
    [InlineData(Format.Pdf)]
    public async Task Copy_SourceView_CopiesSelectionOrRenderedPage(Format format)
    {
        using var data = new TestData();
        var source = new TestDocumentService { Items = [PreviewSamples.Create(data.Path, format)] };
        var search = new FakeSearch();
        using var host = CreateHost(data, source, search);
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(Passage(format, false)), "calibration");
            vm.SelectedResult = vm.Results[0];
            var view = ResultsView(window);
            await UntilAsync(() => view.TargetVisible);
            var canvas = Find<Canvas>(view, "SourceCanvas");
            if (format == Format.Pdf)
            {
                var scroll = Find<ScrollViewer>(view, "SourceScroll");
                var page = canvas.GetVisualDescendants().OfType<Grid>().Single(g => g.ContextMenu is not null &&
                    Canvas.GetTop((Border)g.Parent!) <= scroll.Offset.Y + scroll.Viewport.Height / 2 &&
                    Canvas.GetTop((Border)g.Parent!) + g.Height > scroll.Offset.Y + scroll.Viewport.Height / 2);
                InvokeCopy(page);
                string? text = await window.Clipboard!.TryGetTextAsync();
                Assert.Contains("0003", text);
                Assert.Contains("calibration", text);
                Assert.False(Assert.IsType<MenuItem>(view.PageMenu(" ").Items[0]).IsEnabled);
            }
            else
            {
                var block = canvas.GetVisualDescendants().OfType<CopyTextBlock>().First(b =>
                    b.Inlines!.OfType<Run>().Any(r => r.Text?.Contains("calibration", StringComparison.Ordinal) == true));
                Assert.False(block.IsTabStop);
                Assert.Contains(block.Inlines!.OfType<Run>(), r => r.Background is not null);
                await CheckSelectionAsync(window, block, "calibration");
            }
        });
    }

    private static Point Center(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static async Task CheckSelectionAsync(Window window, CopyTextBlock block, string word)
    {
        Assert.True(block.Focus());
        string text = string.Concat(block.Inlines!.OfType<Run>().Select(r => r.Text));
        block.SelectionStart = text.IndexOf(word, StringComparison.Ordinal);
        block.SelectionEnd = block.SelectionStart + word.Length;
        Press(window, Key.C, PhysicalKey.C, Modifier);
        Assert.Equal(word, await window.Clipboard!.TryGetTextAsync());
        await window.Clipboard!.SetTextAsync("sentinel");
        InvokeCopy(block);
        Assert.Equal(word, await window.Clipboard!.TryGetTextAsync());
    }

    private static void InvokeCopy(Control control)
    {
        var menu = Assert.IsType<ContextMenu>(control.ContextMenu);
        menu.Open(control);
        Dispatcher.UIThread.RunJobs();
        var copy = Assert.IsType<MenuItem>(menu.Items[0]);
        Assert.True(copy.IsEnabled);
        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
    }
}
