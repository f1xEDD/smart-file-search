namespace SmartFileSearch.Core.Search;

/// <summary>A half-open UTF-16 offset range within a fragment or result's text.</summary>
public sealed record TextRange
{
    private readonly int _start;
    private readonly int _end;

    /// <summary>Creates a range from an inclusive start and an exclusive end.</summary>
    public TextRange(int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        _start = start;
        _end = end;
    }

    /// <summary>The zero-based start offset.</summary>
    public int Start
    {
        get => _start;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(Start));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, _end, nameof(Start));
            _start = value;
        }
    }

    /// <summary>The exclusive end offset.</summary>
    public int End
    {
        get => _end;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, _start, nameof(End));
            _end = value;
        }
    }
}
