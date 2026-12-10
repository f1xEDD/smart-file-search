using System.Collections.Immutable;
using System.Text.Json;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Reads one local thesaurus dictionary and reports issues by source entry.</summary>
public sealed class ThesaurusLoader(SearchOptions? options = null)
{
    private readonly SearchOptions _options = options ?? new SearchOptions();

    public async Task<(ThesaurusSource? Source, ImmutableArray<ThesaurusDiagnostic> Diagnostics)> LoadAsync(
        string filePath, bool isEnabled, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();
        JsonDocument document;
        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
            document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, [new ThesaurusDiagnostic(filePath, null, ThesaurusDiagnosticCode.ParseError, null)]);
        }

        using (document)
        {
            try
            {
                return new DictionaryReader(filePath, isEnabled, _options, cancellationToken)
                    .Read(document.RootElement);
            }
            catch (JsonException)
            {
                return (null, [new ThesaurusDiagnostic(filePath, null, ThesaurusDiagnosticCode.ParseError, null)]);
            }
        }
    }

    private sealed class DictionaryReader(
        string filePath, bool isEnabled, SearchOptions options, CancellationToken cancellationToken)
    {
        private const int SchemaVersion = 1;
        private readonly ImmutableArray<ThesaurusRelation>.Builder _relations =
            ImmutableArray.CreateBuilder<ThesaurusRelation>();
        private readonly ImmutableArray<ThesaurusDiagnostic>.Builder _diagnostics =
            ImmutableArray.CreateBuilder<ThesaurusDiagnostic>();
        private readonly HashSet<(string From, string To, ThesaurusRelationType Type)> _seen = [];
        private readonly Dictionary<string, NormalizedTerm> _terms = new(StringComparer.Ordinal);

        public (ThesaurusSource? Source, ImmutableArray<ThesaurusDiagnostic> Diagnostics) Read(JsonElement root)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail(ThesaurusDiagnosticCode.ParseError);
            }

            string name = Path.GetFileNameWithoutExtension(filePath);
            string? description = null;
            ImmutableArray<NegationMarkers> markers = [];
            if (root.TryGetProperty("schemaVersion", out JsonElement version))
            {
                if (version.ValueKind != JsonValueKind.Number ||
                    !version.TryGetInt32(out int number) || number != SchemaVersion)
                {
                    return Fail(ThesaurusDiagnosticCode.UnsupportedSchemaVersion);
                }

                name = ReadString(root, "name") ?? name;
                description = ReadString(root, "description");
                if (root.TryGetProperty("relations", out JsonElement relations))
                {
                    ReadRelations(relations);
                }

                if (root.TryGetProperty("negationMarkers", out JsonElement markerGroups))
                {
                    markers = ReadMarkers(markerGroups);
                }
            }
            else
            {
                int index = 0;
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReadRelation(ReadName(property), property.Value, ThesaurusRelationType.Related,
                        options.RelatedWeight, ThesaurusDirection.Forward, index++, allowPartialTargets: true);
                }
            }

            return (new ThesaurusSource(SchemaVersion, name, description, filePath, isEnabled,
                _relations.ToImmutable(), markers), _diagnostics.ToImmutable());
        }

        private (ThesaurusSource?, ImmutableArray<ThesaurusDiagnostic>) Fail(ThesaurusDiagnosticCode code) =>
            (null, [new ThesaurusDiagnostic(filePath, null, code, null)]);

        private void ReadRelations(JsonElement relations)
        {
            if (relations.ValueKind != JsonValueKind.Array)
            {
                Report(null, ThesaurusDiagnosticCode.ParseError);
                return;
            }

            int index = 0;
            foreach (JsonElement relation in relations.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadSchemaRelation(relation, index++);
            }
        }

        private void ReadSchemaRelation(JsonElement relation, int index)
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
            ReadRelation(from, targets, type.Value, weight, direction.Value, index, allowPartialTargets: false);
        }

        private void ReadRelation(string? from, JsonElement targets, ThesaurusRelationType type, double weight,
            ThesaurusDirection direction, int index, bool allowPartialTargets)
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

            var targetKeys = new HashSet<(string, string, ThesaurusRelationType)>();
            var validTargets = ImmutableArray.CreateBuilder<string>();
            foreach (JsonElement element in targets.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? target = ReadString(element);
                NormalizedTerm? toTerm = target is null ? null : Normalize(target);
                if (target is null || toTerm is null || toTerm.Positions.IsEmpty)
                {
                    Report(index, target is null ? ThesaurusDiagnosticCode.ParseError
                        : ThesaurusDiagnosticCode.EmptyTerm, target ?? from);
                }
                else
                {
                    var key = (fromTerm.LemmaKey, toTerm.LemmaKey, type);
                    if (toTerm.Exact == fromTerm.Exact || _seen.Contains(key) || !targetKeys.Add(key))
                    {
                        Report(index, ThesaurusDiagnosticCode.DuplicateTerm, target);
                    }
                    else
                    {
                        validTargets.Add(target);
                        continue;
                    }
                }

                if (!allowPartialTargets)
                {
                    return;
                }
            }

            if (validTargets.Count != 0)
            {
                _seen.UnionWith(targetKeys);
                _relations.Add(new ThesaurusRelation(from, validTargets.ToImmutable(), type, weight, direction));
            }
        }

        private ImmutableArray<NegationMarkers> ReadMarkers(JsonElement groups)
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
                string language = ReadName(group);
                if (group.Value.ValueKind != JsonValueKind.Array)
                {
                    Report(null, ThesaurusDiagnosticCode.ParseError, language);
                    continue;
                }

                var values = new SortedSet<string>(StringComparer.Ordinal);
                foreach (JsonElement element in group.Value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? marker = ReadString(element);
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

        private void Report(int? index, ThesaurusDiagnosticCode code, string? term = null) =>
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

        private static string ReadName(JsonProperty property)
        {
            try
            {
                return property.Name;
            }
            catch (InvalidOperationException exception)
            {
                throw new JsonException("Invalid dictionary property name.", exception);
            }
        }
    }
}
