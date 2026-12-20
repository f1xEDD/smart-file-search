using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SmartFileSearch.Desktop.Tests;

public sealed partial class SearchResultsTests
{
    [Theory]
    [InlineData(Key.O, PhysicalKey.O)]
    [InlineData(Key.F, PhysicalKey.F)]
    [InlineData(Key.Down, PhysicalKey.ArrowDown)]
    [InlineData(Key.Up, PhysicalKey.ArrowUp)]
    [InlineData(Key.E, PhysicalKey.E)]
    [InlineData(Key.M, PhysicalKey.M)]
    [InlineData(Key.OemComma, PhysicalKey.Comma)]
    [InlineData(Key.Escape, PhysicalKey.Escape)]
    public async Task Shortcuts_SettingsKey_ExecutesDisplayedAction(Key key, PhysicalKey physicalKey)
    {
        using var data = new TestData();
        var source = await CreateSourceAsync(data);
        var search = new FakeSearch();
        var picker = new TestDocumentPicker();
        using var host = CreateHost(data, source, search, configure: services => services.AddSingleton<IDocumentFilePicker>(picker));
        await InWindowAsync(host, async (window, vm) =>
        {
            await ShowResultsAsync(vm, search, Success(NewResult("First"), NewResult("Second", 1)));
            var first = vm.Results[0];
            var second = vm.Results[1];
            if (key is Key.Down or Key.Up)
            {
                Assert.True(SearchField(window).Focus());
            }

            vm.SelectedResult = key == Key.Up ? second : first;
            bool wasExact = vm.SearchExact;
            if (key is Key.Down or Key.Up or Key.Escape)
            {
                Press(window, key, physicalKey);
            }
            else
            {
                Press(window, key, physicalKey, Modifier);
            }

            await vm.FinishPendingWorkAsync();
            switch (key)
            {
                case Key.O:
                    Assert.Equal(1, picker.Calls);
                    break;
                case Key.F:
                    Assert.True(SearchField(window).IsFocused);
                    break;
                case Key.Down:
                    Assert.Same(second, vm.SelectedResult);
                    break;
                case Key.Up:
                    Assert.Same(first, vm.SelectedResult);
                    break;
                case Key.E:
                    Assert.True(first.ShowExplanation);
                    break;
                case Key.M:
                    Assert.Equal(!wasExact, vm.SearchExact);
                    break;
                case Key.OemComma:
                    Assert.True(vm.ShowSettings);
                    break;
                case Key.Escape:
                    Assert.Empty(vm.QueryText);
                    Assert.Null(vm.SelectedResult);
                    break;
            }
        });
    }
}
