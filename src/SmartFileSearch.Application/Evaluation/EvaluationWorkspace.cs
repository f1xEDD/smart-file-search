namespace SmartFileSearch.Application.Evaluation;

/// <summary>Owns the temporary PDFs and isolated index used for one evaluation or benchmark.</summary>
internal sealed class EvaluationWorkspace : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("sfs-evaluation-");

    public string Path => _folder.FullName;

    public void Dispose() => _folder.Delete(recursive: true);
}
