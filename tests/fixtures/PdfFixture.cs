using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SmartFileSearch.TestFixtures;

internal sealed class PdfFixture : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sfs-{Guid.NewGuid():N}.pdf");

    public void Write(Action<PdfDocumentBuilder> build)
    {
        using var builder = new PdfDocumentBuilder();
        build(builder);
        File.WriteAllBytes(Path, builder.Build());
    }

    public static PdfDocumentBuilder.AddedFont LatinFont(PdfDocumentBuilder builder) =>
        builder.AddStandard14Font(Standard14Font.Helvetica);

    public static PdfDocumentBuilder.AddedFont CyrillicFont(PdfDocumentBuilder builder) =>
        builder.AddTrueTypeFont(File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory,
            "fixtures", "fonts", "DejaVuSans.ttf")));

    public static void AddLine(PdfPageBuilder page, PdfDocumentBuilder.AddedFont font,
        string text, double y, double x = 48, double size = 11) =>
        page.AddText(text, size, new PdfPoint(x, y), font);

    public static PdfPageBuilder AddScanPage(PdfDocumentBuilder builder)
    {
        PdfPageBuilder page = builder.AddPage(PageSize.A4);
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNoaGgAAAMEAYFL09IQAAAAAElFTkSuQmCC";
        page.AddPng(Convert.FromBase64String(image), new PdfRectangle(48, 50, 548, 790));
        return page;
    }

    public void Dispose() => File.Delete(Path);
}
