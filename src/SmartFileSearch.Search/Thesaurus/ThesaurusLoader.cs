using System.Collections.Immutable;
using System.Text.Json;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Reads one local thesaurus dictionary and reports issues by source entry.</summary>
public sealed class ThesaurusLoader(SearchOptions? options = null)
{
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxRelations = 100_000;
    private const int MaxTargets = 64;
    private const int SchemaVersion = 1;
    private readonly SearchOptions _options = options ?? new SearchOptions();

    public async Task<(ThesaurusSource? Source, ImmutableArray<ThesaurusDiagnostic> Diagnostics)> LoadAsync(
        string filePath, bool isEnabled, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (new FileInfo(filePath).LinkTarget is not null)
            {
                return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
            }

            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
            if (stream.Length > MaxFileBytes)
            {
                return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
            }

            var json = new DictionaryJsonStream(stream, MaxFileBytes);
            return await ReadDictionaryAsync(json, filePath, isEnabled, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
        }
    }

    private async Task<(ThesaurusSource? Source, ImmutableArray<ThesaurusDiagnostic> Diagnostics)> ReadDictionaryAsync(
        DictionaryJsonStream json, string filePath, bool isEnabled, CancellationToken cancellationToken)
    {
        var start = await json.ReadAsync(parseValue: false, enterArray: false, cancellationToken).ConfigureAwait(false);
        if (start.Kind != JsonTokenType.StartObject)
        {
            return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
        }

        var schemaMetadata = new DictionaryReader(filePath, _options, cancellationToken);
        DictionaryReader? schemaRelations = null;
        // Properties can arrive before schemaVersion. Keep the legacy interpretation until a schema key is found.
        DictionaryReader? legacy = new(filePath, _options, cancellationToken);
        bool? supportedVersion = null;
        string? name = null;
        string? description = null;
        ImmutableArray<NegationMarkers> markers = [];
        int index = 0;

        while (true)
        {
            var property = await json.ReadAsync(parseValue: false, enterArray: false, cancellationToken)
                .ConfigureAwait(false);
            if (property.Kind == JsonTokenType.EndObject)
            {
                break;
            }

            if (property.Kind != JsonTokenType.PropertyName)
            {
                return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
            }

            bool isRelations = property.Name == "relations";
            var value = await json.ReadAsync(parseValue: true, enterArray: isRelations, cancellationToken)
                .ConfigureAwait(false);
            using JsonDocument? document = value.Value;
            if (isRelations)
            {
                legacy = null;
                schemaRelations = new DictionaryReader(filePath, _options, cancellationToken);
                await ReadRelationsAsync(json, value.Kind, schemaRelations, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (document is null)
            {
                return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
            }

            JsonElement element = document.RootElement;
            switch (property.Name)
            {
                case "schemaVersion":
                    legacy = null;
                    supportedVersion = element.ValueKind == JsonValueKind.Number &&
                        element.TryGetInt32(out int number) && number == SchemaVersion;
                    break;
                case "name":
                    name = schemaMetadata.ReadMetadata(element);
                    break;
                case "description":
                    description = schemaMetadata.ReadMetadata(element);
                    break;
                case "negationMarkers":
                    markers = schemaMetadata.ReadMarkers(element);
                    break;
                case null:
                    schemaMetadata.Report(null, ThesaurusDiagnosticCode.ParseError);
                    break;
            }

            legacy?.ReadLegacyRelation(property.Name, element, index);
            index++;
        }

        var end = await json.ReadAsync(parseValue: false, enterArray: false, cancellationToken).ConfigureAwait(false);
        if (end.Kind != JsonTokenType.None)
        {
            return Fail(filePath, ThesaurusDiagnosticCode.ParseError);
        }

        if (legacy is not null)
        {
            return legacy.Build(Path.GetFileNameWithoutExtension(filePath), null, isEnabled, []);
        }

        return supportedVersion == true
            ? schemaMetadata.Build(name ?? Path.GetFileNameWithoutExtension(filePath), description, isEnabled, markers,
                schemaRelations)
            : Fail(filePath, ThesaurusDiagnosticCode.UnsupportedSchemaVersion);
    }

    private static async Task ReadRelationsAsync(DictionaryJsonStream json, JsonTokenType kind,
        DictionaryReader schema, CancellationToken cancellationToken)
    {
        if (kind != JsonTokenType.StartArray)
        {
            schema.Report(null, ThesaurusDiagnosticCode.ParseError);
            return;
        }

        for (int index = 0; ; index++)
        {
            var item = await json.ReadAsync(parseValue: true, enterArray: false, cancellationToken).ConfigureAwait(false);
            if (item.Kind == JsonTokenType.EndArray)
            {
                return;
            }

            using JsonDocument document = item.Value ?? throw new JsonException("Expected a relation.");
            schema.ReadSchemaRelation(document.RootElement, index);
        }
    }

    private static (ThesaurusSource?, ImmutableArray<ThesaurusDiagnostic>) Fail(
        string filePath, ThesaurusDiagnosticCode code) => (null, [new ThesaurusDiagnostic(filePath, null, code, null)]);

    private sealed class DictionaryReader(string filePath, SearchOptions options, CancellationToken cancellationToken)
    {
        private readonly ImmutableArray<ThesaurusRelation>.Builder _relations =
            ImmutableArray.CreateBuilder<ThesaurusRelation>();
        private readonly ImmutableArray<ThesaurusDiagnostic>.Builder _diagnostics =
            ImmutableArray.CreateBuilder<ThesaurusDiagnostic>();
        private readonly HashSet<RelationKey> _seen = [];
        private readonly Dictionary<string, NormalizedTerm> _terms = new(StringComparer.Ordinal);

        public (ThesaurusSource, ImmutableArray<ThesaurusDiagnostic>) Build(string name, string? description,
            bool isEnabled, ImmutableArray<NegationMarkers> markers, DictionaryReader? relations = null) =>
            (new ThesaurusSource(SchemaVersion, name, description, filePath, isEnabled,
                (relations ?? this)._relations.ToImmutable(), markers),
                relations is null ? _diagnostics.ToImmutable() : [.. _diagnostics, .. relations._diagnostics]);

        public void ReadLegacyRelation(string? name, JsonElement value, int index)
        {
            if (IsOverRelationLimit(index))
            {
                return;
            }

            if (name is null)
            {
                Report(index, ThesaurusDiagnosticCode.ParseError);
                return;
            }

            ReadRelation(name, value, ThesaurusRelationType.Related, options.RelatedWeight,
                ThesaurusDirection.Forward, index);
        }

        public void ReadSchemaRelation(JsonElement relation, int index)
        {
            if (IsOverRelationLimit(index))
            {
                return;
            }

            try
            {
                ReadSchemaRelationCore(relation, index);
            }
            catch (JsonException)
            {
                Report(index, ThesaurusDiagnosticCode.ParseError);
            }
        }

        public string? ReadMetadata(JsonElement value)
        {
            try
            {
                return ReadString(value);
            }
            catch (JsonException)
            {
                Report(null, ThesaurusDiagnosticCode.ParseError);
                return null;
            }
        }

        private bool IsOverRelationLimit(int index)
        {
            if (index == MaxRelations)
            {
                Report(index, ThesaurusDiagnosticCode.ParseError);
            }

            return index >= MaxRelations;
        }

        private void ReadSchemaRelationCore(JsonElement relation, int index)
        {
            if (relation.ValueKind != JsonValueKind.Object)
            {
                Report(index, ThesaurusDiagnosticCode.ParseError);
                return;
            }

            string? from = ReadString(relation, "from");
            ThesaurusRelationType? type = ReadString(relation, "type") switch
            {
                "synonym" => ThesaurusRelationType.Synonym,
                "related" => ThesaurusRelationType.Related,
                "abbreviation" => ThesaurusRelationType.Abbreviation,
                "translation" => ThesaurusRelationType.Translation,
                _ => null
            };
            if (type is null)
            {
                Report(index, ThesaurusDiagnosticCode.InvalidType, from);
                return;
            }

            ThesaurusDirection? direction = type is ThesaurusRelationType.Synonym or ThesaurusRelationType.Translation
                ? ThesaurusDirection.Both : ThesaurusDirection.Forward;
            if (relation.TryGetProperty("direction", out JsonElement configuredDirection))
            {
                direction = ReadString(configuredDirection) switch
                {
                    "both" => ThesaurusDirection.Both,
                    "forward" => ThesaurusDirection.Forward,
                    _ => null
                };
            }

            if (direction is null)
            {
                Report(index, ThesaurusDiagnosticCode.InvalidDirection, from);
                return;
            }

            double weight = type switch
            {
                ThesaurusRelationType.Synonym => options.SynonymWeight,
                ThesaurusRelationType.Abbreviation => options.AbbreviationWeight,
                ThesaurusRelationType.Translation => options.TranslationWeight,
                _ => options.RelatedWeight
            };
            if (relation.TryGetProperty("weight", out JsonElement configuredWeight) &&
                (configuredWeight.ValueKind != JsonValueKind.Number || !configuredWeight.TryGetDouble(out weight)))
            {
                weight = double.NaN;
            }

            relation.TryGetProperty("to", out JsonElement targets);
            ReadRelation(from, targets, type.Value, weight, direction.Value, index);
        }

        private void ReadRelation(string? from, JsonElement targets, ThesaurusRelationType type, double weight,
            ThesaurusDirection direction, int index)
        {
            NormalizedTerm? fromTerm = from is null ? null : Normalize(from);
            if (from is null || fromTerm is null || fromTerm.Positions.IsEmpty)
            {
                Report(index, ThesaurusDiagnosticCode.EmptyTerm, from);
                return;
            }

            if (weight is not (>= 0 and <= 1))
            {
                Report(index, ThesaurusDiagnosticCode.InvalidWeight, from);
                return;
            }

            if (targets.ValueKind != JsonValueKind.Array)
            {
                Report(index, ThesaurusDiagnosticCode.ParseError, from);
                return;
            }

            if (targets.GetArrayLength() == 0)
            {
                Report(index, ThesaurusDiagnosticCode.EmptyTerm, from);
                return;
            }

            var validTargets = ImmutableArray.CreateBuilder<string>();
            int targetIndex = 0;
            foreach (JsonElement element in targets.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (targetIndex++ == MaxTargets)
                {
                    Report(index, ThesaurusDiagnosticCode.ParseError, from);
                    break;
                }

                string? target;
                try
                {
                    target = ReadString(element);
                }
                catch (JsonException)
                {
                    Report(index, ThesaurusDiagnosticCode.ParseError, from);
                    continue;
                }

                NormalizedTerm? toTerm = target is null ? null : Normalize(target);
                if (target is null || toTerm is null || toTerm.Positions.IsEmpty)
                {
                    Report(index, target is null ? ThesaurusDiagnosticCode.ParseError
                        : ThesaurusDiagnosticCode.EmptyTerm, target ?? from);
                }
                else
                {
                    RelationKey key = RelationKey.Create(fromTerm, toTerm, type, direction);
                    if (toTerm.LemmaKey == fromTerm.LemmaKey || !_seen.Add(key))
                    {
                        Report(index, ThesaurusDiagnosticCode.DuplicateTerm, target);
                    }
                    else
                    {
                        validTargets.Add(target);
                    }
                }
            }

            if (validTargets.Count != 0)
            {
                _relations.Add(new ThesaurusRelation(from, validTargets.ToImmutable(), type, weight, direction));
            }
        }

        public ImmutableArray<NegationMarkers> ReadMarkers(JsonElement groups)
        {
            var markers = ImmutableArray.CreateBuilder<NegationMarkers>();
            if (groups.ValueKind != JsonValueKind.Object)
            {
                Report(null, ThesaurusDiagnosticCode.ParseError);
                return [];
            }

            foreach (JsonProperty group in groups.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string language;
                try
                {
                    language = group.Name;
                }
                catch (InvalidOperationException)
                {
                    Report(null, ThesaurusDiagnosticCode.ParseError);
                    continue;
                }

                if (group.Value.ValueKind != JsonValueKind.Array)
                {
                    Report(null, ThesaurusDiagnosticCode.ParseError, language);
                    continue;
                }

                var values = new SortedSet<string>(StringComparer.Ordinal);
                foreach (JsonElement element in group.Value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? marker;
                    try
                    {
                        marker = ReadString(element);
                    }
                    catch (JsonException)
                    {
                        marker = null;
                    }

                    if (marker is null)
                    {
                        Report(null, ThesaurusDiagnosticCode.ParseError, language);
                        continue;
                    }

                    string normalized = Normalize(marker).Exact;
                    if (normalized.Length == 0)
                    {
                        Report(null, ThesaurusDiagnosticCode.EmptyTerm, marker);
                    }
                    else
                    {
                        values.Add(normalized);
                    }
                }

                markers.Add(new NegationMarkers(language, [.. values]));
            }

            return markers.ToImmutable();
        }

        private NormalizedTerm Normalize(string term)
        {
            if (!_terms.TryGetValue(term, out NormalizedTerm? normalized))
            {
                normalized = NormalizedTerm.Analyze(term);
                _terms.Add(term, normalized);
            }

            return normalized;
        }

        public void Report(int? index, ThesaurusDiagnosticCode code, string? term = null) =>
            _diagnostics.Add(new ThesaurusDiagnostic(filePath, index, code, term));

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) ? ReadString(value) : null;

        private static string? ReadString(JsonElement element)
        {
            try
            {
                return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
            }
            catch (InvalidOperationException exception)
            {
                // JsonDocument defers decoding strings, including surrogate validation, until access.
                throw new JsonException("Invalid dictionary string.", exception);
            }
        }
    }
}
