using Avalonia.Controls;

namespace SmartFileSearch.Desktop;

public sealed partial class DocumentView : UserControl
{
    public DocumentView() => InitializeComponent();

    internal SearchResultsView ResultsView => SearchResults;
}
