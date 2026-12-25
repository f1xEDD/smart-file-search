using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SmartFileSearch.Desktop.Resources;

namespace SmartFileSearch.Desktop;

public interface IDocumentFilePicker
{
    Task<IReadOnlyList<string?>> PickAsync(TopLevel owner, LocalizedText text, CancellationToken cancellationToken);
}

internal sealed class DocumentFilePicker : IDocumentFilePicker
{
    public async Task<IReadOnlyList<string?>> PickAsync(TopLevel owner, LocalizedText text, CancellationToken cancellationToken)
    {
        if (!owner.StorageProvider.CanOpen)
        {
            return [];
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = text["ChooseFile"],
            AllowMultiple = true,
            FileTypeFilter =
            [
                new(text["SupportedFiles"]) { Patterns = ["*.pdf", "*.docx", "*.txt", "*.md"] },
                new(text["Pdf"]) { Patterns = ["*.pdf"] },
                new(text["Docx"]) { Patterns = ["*.docx"] },
                new(text["Txt"]) { Patterns = ["*.txt"] },
                new(text["Markdown"]) { Patterns = ["*.md"] },
                new(text["AllFiles"]) { Patterns = ["*"] }
            ]
        });
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return files.Select(file => file.TryGetLocalPath()).ToArray();
        }
        finally
        {
            foreach (var file in files)
            {
                file.Dispose();
            }
        }
    }
}
