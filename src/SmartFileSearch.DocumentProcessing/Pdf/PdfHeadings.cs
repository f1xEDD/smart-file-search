using System.Collections.Immutable;

namespace SmartFileSearch.DocumentProcessing.Pdf;

internal sealed class PdfHeadings
{
    public const double MinimumSizeRatio = 1.2;
    public const int MaximumTitleLength = 100;

    // Half-point bins keep the document-wide median bounded even with arbitrary PDF font transforms.
    private readonly long[] _bodySizes = new long[2049];
    private readonly List<(double Size, string Text)> _open = [];
    private long _bodyWeight;

    public double UpdateBodySize(IReadOnlyList<PdfPageLine> lines)
    {
        double previous = GetMedian();
        bool hasProse = false;
        foreach (PdfPageLine line in lines)
        {
            if (!line.IsTableRow && line.FontSize > 0 && line.Text.Count(' ') >= 3 &&
                (lines.Count != 1 || previous == 0 || line.FontSize < MinimumSizeRatio * previous ||
                    line.Text.Length > MaximumTitleLength))
            {
                AddSample(line.FontSize, line.Text.Length);
                hasProse = true;
            }
        }

        if (!hasProse)
        {
            double[] sizes = lines.Where(line => !line.IsTableRow && line.FontSize > 0)
                .Select(line => line.FontSize).Order().ToArray();
            if (sizes.Length > 0)
            {
                double fallback = sizes[(sizes.Length - 1) / 2];
                if (previous == 0 || fallback < MinimumSizeRatio * previous)
                {
                    AddSample(fallback, 1);
                }
            }
        }

        return GetMedian();
    }

    private void AddSample(double size, int weight)
    {
        int bin = (int)Math.Clamp(Math.Round(size * 2), 1, _bodySizes.Length - 1);
        _bodySizes[bin] += weight;
        _bodyWeight += weight;
    }

    private double GetMedian()
    {
        if (_bodyWeight == 0)
        {
            return 0;
        }

        long cumulative = 0;
        int lower = 0;
        for (int bin = 1; bin < _bodySizes.Length; bin++)
        {
            cumulative += _bodySizes[bin];
            if (lower == 0 && cumulative > (_bodyWeight - 1) / 2)
            {
                lower = bin;
            }

            if (cumulative > _bodyWeight / 2)
            {
                return (lower + bin) / 4d;
            }
        }

        return 0;
    }

    public ImmutableArray<string> Open(double size, string text)
    {
        while (_open.Count > 0 && _open[^1].Size <= size)
        {
            _open.RemoveAt(_open.Count - 1);
        }

        ImmutableArray<string> parent = [.. _open.Select(heading => heading.Text)];
        _open.Add((size, text));
        return parent;
    }
}
