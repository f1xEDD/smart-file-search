using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchToolbar : UserControl
{
    public SearchToolbar() => InitializeComponent();

    internal bool FocusSearch() => SearchField.Focus(NavigationMethod.Tab);

    internal bool HasSearchFocus => SearchField.IsKeyboardFocusWithin;

    private void OnClearClick(object? sender, RoutedEventArgs args) => FocusSearch();
}
