using SmartFileSearch.Core.Extraction;
using Xunit;

namespace SmartFileSearch.UnitTests.DocumentProcessing;

internal sealed class ExtractionTestSource : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-extraction-");

    public string FilePath(string extension) => Path.Combine(_directory.FullName, $"source{extension}");

    public static async Task<Block[]> ReadAsync(IDocumentExtractor extractor, string path,
        CancellationToken cancellationToken)
    {
        await using var document = await extractor.ExtractAsync(path, null, cancellationToken);
        var blocks = new List<Block>();
        await foreach (var block in document.ReadBlocksAsync(cancellationToken))
        {
            blocks.Add(block);
        }

        Assert.True(document.IsCompleted);
        Assert.Empty(document.Warnings);
        return [.. blocks];
    }

    public static string AssertCanonical(IReadOnlyList<Block> blocks)
    {
        int start = 0;
        string canonical = string.Join('\n', blocks.Select(block => block.Text));
        foreach (Block block in blocks)
        {
            Assert.Equal(start, block.Location.CharStart);
            Assert.Equal(block.Text, canonical[start..(int)block.Location.CharEnd]);
            Assert.Null(block.Location.PageStart);
            Assert.Null(block.Location.PageEnd);
            start = (int)block.Location.CharEnd + 1;
        }

        return canonical;
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
