using System.Text.Json;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Reads dictionary properties and relation entries without buffering the root object.</summary>
internal sealed class DictionaryJsonStream(Stream stream, int maxBytes)
{
    private byte[] _buffer = new byte[4096];
    private int _start;
    private int _end;
    private int _totalBytes;
    private bool _endOfStream;
    private bool _atStart = true;
    private JsonReaderState _state;

    public async ValueTask<Item> ReadAsync(bool parseValue, bool enterArray, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryRead(parseValue, enterArray, out Item item))
            {
                return item;
            }

            if (_start != 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Min(_buffer.Length * 2, maxBytes + 1));
            }

            int count = Math.Min(_buffer.Length - _end, maxBytes + 1 - _totalBytes);
            int read = await stream.ReadAsync(_buffer.AsMemory(_end, count), cancellationToken)
                .ConfigureAwait(false);
            _totalBytes += read;
            if (_totalBytes > maxBytes)
            {
                throw new JsonException("The dictionary exceeds the file size limit.");
            }

            _end += read;
            _endOfStream = read == 0;
        }
    }

    private bool TryRead(bool parseValue, bool enterArray, out Item item)
    {
        item = default;
        if (_atStart)
        {
            // Await enough bytes to distinguish a UTF-8 BOM from a partial first token.
            if (_totalBytes < 3 && !_endOfStream)
            {
                return false;
            }

            if (_buffer.AsSpan(0, _end).StartsWith("\uFEFF"u8))
            {
                _start = 3;
            }

            _atStart = false;
        }

        var reader = new Utf8JsonReader(_buffer.AsSpan(_start, _end - _start), _endOfStream, _state);
        if (!reader.Read())
        {
            Advance(reader);
            return _endOfStream;
        }

        string? name = null;
        JsonDocument? value = null;
        JsonTokenType kind = reader.TokenType;
        if (kind == JsonTokenType.PropertyName)
        {
            try
            {
                name = reader.GetString();
            }
            catch (InvalidOperationException)
            {
                // The loader reports the invalid property name using its entry index.
            }
        }
        else if (parseValue && kind is not (JsonTokenType.EndArray or JsonTokenType.EndObject) &&
            !(enterArray && kind == JsonTokenType.StartArray) &&
            !JsonDocument.TryParseValue(ref reader, out value))
        {
            return false;
        }

        item = new Item(kind, name, value);
        Advance(reader);
        return true;
    }

    private void Advance(Utf8JsonReader reader)
    {
        _start += (int)reader.BytesConsumed;
        _state = reader.CurrentState;
    }

    internal readonly record struct Item(JsonTokenType Kind, string? Name, JsonDocument? Value);
}
