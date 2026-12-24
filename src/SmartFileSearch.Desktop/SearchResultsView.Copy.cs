using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchResultsView
{
    private void OnCardLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is not Border { ContextMenu: null } card) return;

        var copy = new MenuItem();
        card.ContextMenu = new ContextMenu { Items = { copy } };
        card.ContextMenu.Opening += (_, _) => copy.Header = _model?.Text["CopyFragment"];
        copy.Click += (_, _) =>
        {
            if (card.DataContext is ResultRow row) _model?.CopyFragment(row);
        };
    }

    private void OnResultKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.C && args.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)
            && ResultList.SelectedItem is ResultRow row && _model is { } model)
        {
            args.Handled = true;
            model.CopyFragment(row);
        }
    }

    internal ContextMenu PageMenu(string text)
    {
        var copy = new MenuItem { IsEnabled = !string.IsNullOrWhiteSpace(text) };
        var menu = new ContextMenu { Items = { copy } };
        menu.Opening += (_, _) => copy.Header = _model?.Text["CopyPageText"];
        copy.Click += (_, _) =>
        {
            if (copy.IsEnabled && _model is { } model) _ = model.CopyTextAsync(text);
        };
        return menu;
    }
}
