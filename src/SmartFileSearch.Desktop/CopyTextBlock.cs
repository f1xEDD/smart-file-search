using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace SmartFileSearch.Desktop;

public class CopyTextBlock : SelectableTextBlock
{
    // Retain the shell's TextBlock typography and provide explicit selection colours.
    protected override Type StyleKeyOverride => typeof(TextBlock);

    public CopyTextBlock()
    {
        Focusable = true;
        Background = Brushes.Transparent;
        Bind(SelectionBrushProperty, this.GetResourceObservable("Accent"));
        Bind(SelectionForegroundBrushProperty, this.GetResourceObservable("Content"));
        var copy = new MenuItem();
        ContextMenu = new ContextMenu { Items = { copy } };
        ContextMenu.Opened += (_, _) =>
        {
            copy.Header = Model?.Text["PreviewCopy"];
            copy.IsEnabled = SelectionStart != SelectionEnd;
        };
        copy.Click += (_, _) => CopySelection();
        CopyingToClipboard += (_, args) =>
        {
            args.Handled = true;
            CopySelection();
        };
    }

    private MainWindowViewModel? Model => this.FindAncestorOfType<SearchResultsView>()?.DataContext as MainWindowViewModel;

    protected virtual string SelectionText => SelectedText;

    private void CopySelection()
    {
        if (SelectionText is { Length: > 0 } text && Model is { } model)
            _ = model.CopyTextAsync(text);
    }
}
