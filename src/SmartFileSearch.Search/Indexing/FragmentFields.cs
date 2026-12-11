using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using SmartFileSearch.Core.Extraction;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Search.Analysis;

namespace SmartFileSearch.Search.Indexing;

internal static class FragmentFields
{
    // PDF extraction changes the indexed text and section paths.
    internal const int SchemaVersion = 3;
    internal const string FragmentId = "fragment_id";
    private const string OriginalText = "original_text";
    private const string Location = "location";
    private const string SectionPathField = "section_path";
    private const string HeadingText = "heading_text";
    private const string Previous = "prev";
    private const string Next = "next";
    private const string WordCount = "word_count";

    private static readonly string[] BodyFields = [SearchFields.Exact, SearchFields.Stem, SearchFields.Lemma];
    private static readonly FieldType AnalyzedFieldType =
        CreateAnalyzedFieldType(IndexOptions.DOCS_AND_FREQS_AND_POSITIONS);
    private static readonly FieldType NgramFieldType =
        CreateAnalyzedFieldType(IndexOptions.DOCS_AND_FREQS, omitNorms: true);

    public static Document Encode(Fragment fragment)
    {
        var document = new Document
        {
            new StringField(FragmentId, FormatId(fragment.FragmentId), Field.Store.YES),
            new StoredField(OriginalText, fragment.Text),
            new StoredField(Location, EncodeLocation(fragment.Location)),
            new StoredField(SectionPathField, JsonSerializer.SerializeToUtf8Bytes(fragment.SectionPath.Headings)),
            new StoredField(HeadingText, fragment.HeadingText),
            new StoredField(WordCount, fragment.WordCount),
            new Field(SearchFields.Heading, fragment.HeadingText, AnalyzedFieldType),
            new Field(SearchFields.HeadingLemma, fragment.HeadingText, AnalyzedFieldType)
        };
        foreach (string field in BodyFields)
        {
            document.Add(new Field(field, fragment.Text, AnalyzedFieldType));
        }

        document.Add(new Field(SearchFields.Ngram, fragment.Text, NgramFieldType));

        if (fragment.PrevId is int previous)
        {
            document.Add(new StoredField(Previous, previous));
        }

        if (fragment.NextId is int next)
        {
            document.Add(new StoredField(Next, next));
        }

        return document;
    }

    public static Fragment Decode(Guid documentId, Document document)
    {
        var section = document.GetBinaryValue(SectionPathField) ?? throw MissingField(SectionPathField);
        var location = document.GetBinaryValue(Location) ?? throw MissingField(Location);
        return new Fragment(
            int.Parse(document.Get(FragmentId, CultureInfo.InvariantCulture) ?? throw MissingField(FragmentId), CultureInfo.InvariantCulture),
            documentId,
            document.Get(OriginalText, CultureInfo.InvariantCulture) ?? throw MissingField(OriginalText),
            new SectionPath(JsonSerializer.Deserialize<ImmutableArray<string>>(section.Bytes.AsSpan(section.Offset, section.Length))),
            document.Get(HeadingText, CultureInfo.InvariantCulture) ?? throw MissingField(HeadingText),
            DecodeLocation(location.Bytes, location.Offset, location.Length),
            document.GetField(Previous)?.GetInt32Value(),
            document.GetField(Next)?.GetInt32Value(),
            document.GetField(WordCount)?.GetInt32Value() ?? throw MissingField(WordCount));
    }

    public static string FormatId(int fragmentId) => fragmentId.ToString(CultureInfo.InvariantCulture);

    private static FieldType CreateAnalyzedFieldType(IndexOptions indexOptions, bool omitNorms = false)
    {
        var type = new FieldType(TextField.TYPE_NOT_STORED)
        {
            IndexOptions = indexOptions,
            OmitNorms = omitNorms
        };
        type.Freeze();
        return type;
    }

    private static byte[] EncodeLocation(SourceLocation location)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write7BitEncodedInt64(location.CharStart);
        writer.Write7BitEncodedInt64(location.CharEnd - location.CharStart);
        writer.Write7BitEncodedInt(location.PageStart ?? 0);
        writer.Write7BitEncodedInt(location.PageEnd ?? 0);
        writer.Write7BitEncodedInt(location.LineStart ?? 0);
        writer.Write7BitEncodedInt(location.LineEnd ?? 0);
        writer.Write7BitEncodedInt(location.ParagraphIndex ?? -1);
        writer.Write7BitEncodedInt(location.Regions.Length);
        foreach (PdfRegion region in location.Regions)
        {
            writer.Write7BitEncodedInt(region.PageNumber);
            writer.Write(region.Left);
            writer.Write(region.Bottom);
            writer.Write(region.Right);
            writer.Write(region.Top);
        }

        return bytes.ToArray();
    }

    private static SourceLocation DecodeLocation(byte[] bytes, int offset, int length)
    {
        using var stream = new MemoryStream(bytes, offset, length, writable: false);
        using var reader = new BinaryReader(stream);
        long start = reader.Read7BitEncodedInt64();
        long end = checked(start + reader.Read7BitEncodedInt64());
        int pageStart = reader.Read7BitEncodedInt();
        int pageEnd = reader.Read7BitEncodedInt();
        int lineStart = reader.Read7BitEncodedInt();
        int lineEnd = reader.Read7BitEncodedInt();
        int paragraph = reader.Read7BitEncodedInt();
        int regionCount = reader.Read7BitEncodedInt();
        if (regionCount < 0 || regionCount > (stream.Length - stream.Position) / 33)
        {
            throw new InvalidDataException("Invalid stored PDF region count.");
        }

        var regions = ImmutableArray.CreateBuilder<PdfRegion>(regionCount);
        for (int index = 0; index < regionCount; index++)
        {
            regions.Add(new PdfRegion(reader.Read7BitEncodedInt(), reader.ReadDouble(), reader.ReadDouble(),
                reader.ReadDouble(), reader.ReadDouble()));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("Unexpected bytes after the stored source location.");
        }

        return new SourceLocation(start, end,
            pageStart == 0 ? null : pageStart, pageEnd == 0 ? null : pageEnd,
            lineStart == 0 ? null : lineStart, lineEnd == 0 ? null : lineEnd,
            paragraph == -1 ? null : paragraph, regions.MoveToImmutable());
    }

    private static InvalidDataException MissingField(string field) => new($"Missing stored index field '{field}'.");
}
