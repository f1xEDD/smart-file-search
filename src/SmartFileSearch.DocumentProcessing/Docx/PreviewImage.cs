extern alias OpenXml;

using OpenXml::DocumentFormat.OpenXml.Packaging;

namespace SmartFileSearch.DocumentProcessing.Docx;

internal static class PreviewImage
{
    internal static Stream Open(string path, string id, CancellationToken cancellationToken)
    {
        using var package = WordprocessingDocument.Open(path, false);
        if (package.MainDocumentPart?.GetPartById(id) is not ImagePart image)
            throw new InvalidDataException();
        using var input = image.GetStream();
        var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (output.Length + read > 32 * 1024 * 1024) throw new InvalidDataException();
            output.Write(buffer, 0, read);
        }
        output.Position = 0;
        return output;
    }
}
