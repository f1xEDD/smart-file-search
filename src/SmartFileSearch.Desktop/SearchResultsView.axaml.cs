using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchResultsView : UserControl
{
    private bool _stacked;

    public SearchResultsView()
    {
        InitializeComponent();
        InitializeSource();
        InitializeSplitter();
        ResultList.KeyDown += OnResultKeyDown;
        SizeChanged += (_, args) => ArrangeColumns(args.NewSize.Width < 900);
    }

    internal ListBox ResultsList => ResultList;

    internal void AlignPreviewToTop() => Dispatcher.UIThread.Post(() =>
    {
        if (MainPassage.IsEffectivelyVisible && MainPassage.TranslatePoint(default, PreviewContent) is { } position)
        {
            PreviewScroll.Offset = new Vector(PreviewScroll.Offset.X, position.Y - MainPassage.Margin.Top);
        }
    }, DispatcherPriority.Loaded);

    private void OnExplanationClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ResultRow row })
        {
            KeepResultVisible(row);
        }
    }

    internal void KeepResultVisible(ResultRow row)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ResultList.SelectedItem, row))
            {
                ResultList.ScrollIntoView(row);
                ResultList.ContainerFromIndex(row.Index)?.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ArrangeColumns(bool stacked)
    {
        if (_stacked == stacked)
        {
            return;
        }

        _stacked = stacked;
        ResultLayout.ColumnDefinitions = new(stacked ? "*" : "*,*");
        ResultLayout.RowDefinitions = new(stacked ? _source is null ? "3*,2*" : "*,4*" : "*");
        Grid.SetColumn(PreviewColumn, stacked ? 0 : 1);
        Grid.SetRow(PreviewColumn, stacked ? 1 : 0);
        PreviewColumn.BorderThickness = stacked ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
    }
}
