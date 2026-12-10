using SmartFileSearch.Core.Documents;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Indexing;

public sealed class IndexVersionProvider : IIndexVersionProvider
{
    public int IndexSchemaVersion => FragmentFields.SchemaVersion;

    public int AnalyzerVersion => SearchFields.AnalyzerVersion;
}
