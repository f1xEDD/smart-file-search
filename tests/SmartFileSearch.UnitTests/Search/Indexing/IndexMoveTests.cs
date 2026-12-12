using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Search.Indexing;
using Xunit;

using FileFormat = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.UnitTests.Search.Indexing;

public sealed class IndexMoveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_PublicationMoveGetsSharingViolation_RetriesAndPreservesLastCommitOnFailure(bool exhaust)
    {
        var token = TestContext.Current.CancellationToken;
        DirectoryInfo storage = Directory.CreateTempSubdirectory("sfs-move-test-");
        try
        {
            string sourceFile = Path.Combine(storage.FullName, "source.txt");
            await File.WriteAllTextAsync(sourceFile, "synthetic publication source", token);
            var source = new FileInfo(sourceFile);
            Guid id = Guid.NewGuid();
            var record = new DocumentRecord(id, sourceFile, source.Name, source.Length, source.LastWriteTimeUtc,
                new string('A', 64), FileFormat.Txt, new DocumentMetadata(), IndexState.None, 0, 0, null, null);
            int stagedMoves = 0;
            int restoreMoves = 0;
            bool replacing = false;
            using var index = new LuceneDocumentIndex(Path.Combine(storage.FullName, "indexes"))
            {
                MoveDirectory = (from, to) =>
                {
                    if (replacing && from.EndsWith(".building", StringComparison.Ordinal) &&
                        (++stagedMoves <= 2 || exhaust))
                    {
                        throw new IOException("Synthetic sharing violation.", unchecked((int)0x80070020));
                    }
                    if (replacing && from.EndsWith(".previous", StringComparison.Ordinal))
                    {
                        restoreMoves++;
                        throw new UnauthorizedAccessException("Synthetic blocked rollback.");
                    }

                    Directory.Move(from, to);
                }
            };
            await index.BuildAsync(record, Fragments(id, "old calibration"), null, token);
            replacing = true;

            if (exhaust)
            {
                var exception = await Assert.ThrowsAsync<DocumentProcessingException>(() =>
                    index.BuildAsync(record, Fragments(id, "new calibration"), null, token));
                Assert.Equal(DocumentErrorCode.IndexStorageFailed, exception.Code);
                Assert.Equal(10, stagedMoves);
                Assert.Equal(10, restoreMoves);
                Assert.Equal("old calibration", (await index.GetFragmentAsync(id, 0, token))!.Text);
                Assert.Equal(id, (await index.GetPublishedDocumentAsync(id, token)).DocumentId);
                Assert.Equal(id, (await index.ReadPublishedCommitAsync(id, token)).DocumentId);
            }
            else
            {
                await index.BuildAsync(record, Fragments(id, "new calibration"), null, token);
                Assert.Equal(3, stagedMoves);
                Assert.Equal(0, restoreMoves);
                Assert.Equal("new calibration", (await index.GetFragmentAsync(id, 0, token))!.Text);
            }

            Assert.Empty(Directory.EnumerateDirectories(index.IndexesDirectory, "*.building"));
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }

    private static async IAsyncEnumerable<Fragment> Fragments(Guid documentId, string text)
    {
        await Task.Yield();
        yield return new Fragment(0, documentId, text, new SectionPath([]), "", new SourceLocation(0, text.Length),
            null, null, 2);
    }
}
