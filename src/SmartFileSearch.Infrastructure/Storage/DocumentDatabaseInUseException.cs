namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Another process is using the local library database.</summary>
public sealed class DocumentDatabaseInUseException(string path, Exception innerException)
    : Exception($"The document database is in use: '{path}'.", innerException);
