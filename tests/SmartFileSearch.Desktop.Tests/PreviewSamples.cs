using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using SkiaSharp;
using SmartFileSearch.Application.Library;
using SmartFileSearch.TestFixtures;
using UglyToad.PdfPig.Content;
using Format = SmartFileSearch.Core.Documents.DocumentFormat;

namespace SmartFileSearch.Desktop.Tests;

internal static class PreviewSamples
{
    internal const string Title = "Station 04 / Inspection";
    internal const string Line = "Check the calibration before each shift.";
    internal const string Note = "Record the calibration in the log.";
    internal const string Intro = "Equipment register";
    internal const int Prefix = 20;
    internal const string Entry = "Maintenance schedule";

    internal static DocumentListItem Create(string root, Format format, bool large = false)
    {
        string path = Path.Combine(root, "Мастерская 04." + (format == Format.Markdown ? "md" : format.ToString().ToLowerInvariant()));
        switch (format)
        {
            case Format.Pdf when large:
                WritePdf(path, 1500);
                break;
            case Format.Pdf:
                using (var file = new PdfFixture())
                {
                    file.Write(builder =>
                    {
                        var font = PdfFixture.LatinFont(builder);
                        for (int i = 0; i < 5; i++)
                        {
                            var page = builder.AddPage(PageSize.A4);
                            PdfFixture.AddLine(page, font, Title, 505, 55, 24);
                            PdfFixture.AddLine(page, font, Line, 465, 55, 18);
                            PdfFixture.AddLine(page, font, Note, 425, 55, 18);
                            PdfFixture.AddLine(page, font, $"Workshop   /   {i + 1:D4}", 390, 55, 13);
                        }
                    });
                    File.Copy(file.Path, path);
                }
                break;
            case Format.Docx:
                WriteWord(path, large);
                break;
            default:
                string middle = format == Format.Markdown
                    ? $"# {Title}\n\nCheck the **calibration** before *each shift*.\n\n{Note}\n\n- Verify `A04`\n- [Log](https://example.invalid)\n\n| Device | Status |\n|---|---|\n| A04 | Ready |"
                    : $"{Title}\n\n{Line}\n\n{Note}";
                File.WriteAllText(path, string.Join("\n\n", Enumerable.Repeat(Entry, Prefix).Append(middle)
                    .Concat(Enumerable.Repeat(Intro, Prefix))));
                break;
        }
        return Describe(path, format);
    }

    internal static DocumentListItem Describe(string path, Format format)
    {
        var item = TestDocumentService.Item(path);
        using var stream = File.OpenRead(path);
        return item with { Document = item.Document with { Format = format, SizeBytes = stream.Length,
            ContentSha256 = Convert.ToHexString(SHA256.HashData(stream)), LastWriteUtc = File.GetLastWriteTimeUtc(path) } };
    }

    internal static void WritePdf(string path, int pages, bool rotate = false)
    {
        using var output = File.Create(path);
        List<long> offsets = [];
        void Write(string value) => output.Write(Encoding.ASCII.GetBytes(value));
        void Object(string value)
        {
            offsets.Add(output.Position);
            Write($"{offsets.Count} 0 obj\n{value}\nendobj\n");
        }
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object($"<< /Type /Pages /Count {pages} /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{4 + i * 2} 0 R"))}] >>");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (int i = 0; i < pages; i++)
        {
            string crop = rotate ? "/Rotate 90 /CropBox [20 35 560 805]" : "";
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] {crop} /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
            var content = new StringBuilder("BT /F1 10 Tf 55 770 Td 17 TL\n");
            for (int line = 0; line < 42; line++)
            {
                string text = line switch
                {
                    16 => Title, 17 => Line, 18 => Note,
                    _ => $"Unit {i + 1:D4} section {line:D2}. Inspect the pump housing and record the pressure before starting the motor."
                };
                content.Append('(').Append(text).Append(") Tj T*\n");
            }
            content.Append("ET\n");
            Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }
        long xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }

    private const string Detail = "Inspect the pump housing and record the pressure before starting the motor. Verify the readings against the operating limits.";
    private const string Cell = "Pump | sensor";
    internal static long DeepOffset(int groups) =>
        (long)(Entry.Length + 1) * Prefix + groups * (8 * (Detail.Length + 6) + Cell.Length + 3 + 5 + 1);

    private static void WriteWord(string path, bool large)
    {
        using var document = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Write(main.AddNewPart<NumberingDefinitionsPart>(), $"""
            <w:numbering xmlns:w="{ns}">
              <w:abstractNum w:abstractNumId="0"><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/></w:lvl></w:abstractNum>
              <w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>
            </w:numbering>
            """);
        var xml = new StringBuilder($"""
            <w:document xmlns:w="{ns}" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
              xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"
              xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing"
              xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture"><w:body>
            """);
        for (int i = 0; i < Prefix; i++) xml.Append($"<w:p><w:r><w:t>{Entry}</w:t></w:r></w:p>");
        if (large) AppendGroups(0, 240);
        xml.Append(CultureInfo.InvariantCulture, $"""
            <w:p><w:pPr><w:outlineLvl w:val="0"/></w:pPr><w:r><w:t>{Title}</w:t></w:r></w:p>
            <w:p><w:r><w:t xml:space="preserve">Check the </w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>calibration</w:t></w:r>
            <w:r><w:t xml:space="preserve"> before </w:t></w:r><w:r><w:rPr><w:i/></w:rPr><w:t>each shift.</w:t></w:r></w:p>
            <w:p><w:pPr><w:pageBreakBefore w:val="0"/><w:shd w:fill="222222"/></w:pPr><w:r><w:rPr><w:color w:val="FFFFFF"/><w:rPrChange w:id="1" w:author="Test"><w:rPr><w:b/></w:rPr></w:rPrChange></w:rPr><w:t>{Note}</w:t></w:r></w:p>
            <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr><w:r><w:t>Verify the reference sensor.</w:t></w:r></w:p>
            <w:tbl><w:tr><w:tc><w:tcPr><w:gridSpan w:val="2"/></w:tcPr><w:p><w:r><w:t>Pressure | sensor</w:t></w:r></w:p></w:tc>
            <w:tc><w:p><w:r><w:t>Ready</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
            """);
        using var image = new SKBitmap(800, 100);
        using var canvas = new SKCanvas(image);
        canvas.Clear(new SKColor(32, 63, 94));
        using var paint = new SKPaint { Color = new SKColor(115, 222, 190), StrokeWidth = 6, IsAntialias = true };
        for (int x = 20; x < 780; x += 16) canvas.DrawLine(x, 80, x, 47 + 23 * MathF.Sin(x / 55f), paint);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        AddPicture("chart", png, false);
        if (large) AppendGroups(240, 300);

        void AppendGroups(int first, int end)
        {
            using var brush = new SKPaint { Color = new SKColor(32, 63, 94) };
            for (int i = first; i < end; i++)
            {
                for (int j = 0; j < 8; j++)
                    xml.Append(CultureInfo.InvariantCulture, $"<w:p><w:r><w:t>{8 * i + j:D4} {Detail}</w:t></w:r></w:p>");
                xml.Append($"<w:tbl><w:tr><w:tc><w:p><w:r><w:t>{Cell}</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>Ready</w:t></w:r></w:p></w:tc></w:tr></w:tbl>");
                bool jpeg = i % 2 == 0;
                int width = jpeg ? 750 + i % 5 * 80 : 212 + i % 5 * 20;
                using var photo = new SKBitmap(width, width * 2 / 3, SKColorType.Bgra8888, SKAlphaType.Opaque);
                new Random(i).NextBytes(photo.GetPixelSpan());
                using var drawing = new SKCanvas(photo);
                brush.Color = new SKColor(32, 63, 94);
                drawing.DrawRect(0, 0, width, photo.Height / 2, brush);
                // Synthetic instrument display with a trace and a textured lower panel.
                brush.Color = new SKColor(32, 63, 94, 40);
                drawing.DrawRect(0, photo.Height / 2, width, photo.Height / 2, brush);
                brush.Color = new SKColor(115, 222, 190);
                for (int x = 10; x < width; x += 16)
                    drawing.DrawLine(x, photo.Height * .46f, x, photo.Height * (.25f + .18f * MathF.Sin((x + i) / 25f)), brush);
                using var encoded = photo.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 72);
                AddPicture($"img{i}", encoded, jpeg);
            }
        }

        void AddPicture(string id, SKData bytes, bool jpeg)
        {
            var part = main.AddImagePart(jpeg ? ImagePartType.Jpeg : ImagePartType.Png, id);
            using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
            bytes.SaveTo(stream);
            xml.Append(CultureInfo.InvariantCulture, $"""
                <w:p><w:r><w:drawing><wp:inline><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">
                <pic:pic><pic:blipFill><a:blip r:embed="{id}"/></pic:blipFill></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
                """);
        }
        for (int i = 0; i < Prefix; i++) xml.Append($"<w:p><w:r><w:t>{Intro}</w:t></w:r></w:p>");
        Write(main, xml.Append("</w:body></w:document>").ToString());

        static void Write(OpenXmlPart part, string text)
        {
            using var writer = new StreamWriter(part.GetStream(FileMode.Create, FileAccess.Write));
            writer.Write(text);
        }
    }
}
