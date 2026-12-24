using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SmartFileSearch.Application.Preview;
using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchResultsView
{
    private readonly Dictionary<int, Tile> _visible = [];
    private MainWindowViewModel? _model;
    private DocumentPreview? _source;
    private PreviewMatch[] _hits = [];
    private int _current = -1;
    private double _zoom;
    private double _width;
    private double[] _tops = [];
    private double[] _heights = [];
    private int? _pending;
    private PreviewMatch? _destination;
    private int _dirty;
    private static readonly SemaphoreSlim Decoders = new(2);
    private bool _queued;
    private bool Pdf => _source?.Format == Core.Documents.DocumentFormat.Pdf;
    private double Dpi => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private void InitializeSource()
    {
        DataContextChanged += (_, _) => Connect(DataContext as MainWindowViewModel);
        AttachedToVisualTree += (_, args) =>
        {
            if (args.RootVisual is TopLevel root) root.ScalingChanged += OnScalingChanged;
            Connect(DataContext as MainWindowViewModel);
        };
        DetachedFromVisualTree += (_, args) =>
        {
            if (args.RootVisual is TopLevel root) root.ScalingChanged -= OnScalingChanged;
            Connect(null);
        };
        SourceScroll.ScrollChanged += (_, _) => QueueLayout();
        SourceScroll.SizeChanged += (_, _) => ResetLayout();
        ActualThemeVariantChanged += (_, _) => ResetLayout();
    }

    private void OnScalingChanged(object? sender, EventArgs args) => ResetLayout();

    private void Connect(MainWindowViewModel? model)
    {
        if (_model is not null) _model.PropertyChanged -= OnPreviewChanged;
        _model = model;
        RefreshAnswerHeight();
        if (model is not null) model.PropertyChanged += OnPreviewChanged;
        SetSource();
    }

    private void OnPreviewChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.AnswerHeight)) RefreshAnswerHeight();
        if (args.PropertyName == nameof(MainWindowViewModel.SourcePreview)) SetSource();
        if (args.PropertyName == nameof(MainWindowViewModel.Text)) UpdateCounter();
    }

    private void SetSource()
    {
        var previous = _source;
        _source = _model?.SourcePreview;
        bool reuse = previous is not null && previous.Blocks == _source?.Blocks;
        if (_stacked) ResultLayout.RowDefinitions = new(_source is null ? "3*,2*" : "*,4*");
        _hits = [];
        _current = -1;
        if (!reuse) _zoom = 0;
        ZoomTools.IsVisible = Pdf;
        UpdateCounter();
        if (reuse && previous!.Matches == _source!.Matches && _source.Target < _heights.Length)
        {
            _destination = null;
            _pending = _source.Target;
            foreach (var (index, tile) in _visible.ToArray())
            {
                if (tile.Ready && tile.Images.Count > 0 && !Pdf) continue;
                if (!tile.Ready)
                {
                    tile.Dispose();
                    _visible.Remove(index);
                    SourceCanvas.Children.Remove(tile.Host);
                    continue;
                }
                tile.Ready = false;
                _model!.TrackPreviewWork(PopulateAsync(_source, index, tile));
            }
            QueueLayout();
        }
        else ResetLayout();
        if (_source is { } source) _model!.TrackPreviewWork(CountAsync(source));
    }

    private async Task CountAsync(DocumentPreview source)
    {
        try
        {
            await source.Completion;
            if (_source != source) return;
            if (_heights.Length < source.Blocks.Count)
            {
                int start = _heights.Length;
                Array.Resize(ref _heights, source.Blocks.Count);
                Array.Fill(_heights, 42d, start, _heights.Length - start);
                Array.Resize(ref _tops, _heights.Length + 1);
                QueueLayout();
            }
            var matches = await source.Matches;
            if (_source != source) return;
            _hits = matches;
            int first = Array.FindIndex(matches, m => m.Index > source.Target || m.Index == source.Target &&
                (Pdf || source.Offset(m.Index) + m.Start >= (source.Citation ?? source.Selection).CharStart));
            _current = matches.Length == 0 ? -1 : Math.Max(0, first);
            UpdateCounter();
        }
        catch (Exception) { /* LoadSourceAsync presents extraction errors. */ }
    }

    private void UpdateCounter() => MatchCounter.Text = _model?.Text.Format("MatchCount", _current + 1, _hits.Length);

    internal void MoveMatch(int step)
    {
        if (_hits.Length == 0) return;
        _current = (_current + step + _hits.Length) % _hits.Length;
        UpdateCounter();
        _destination = _hits[_current];
        _pending = _hits[_current].Index;
        QueueLayout();
    }

    private void PreviousMatch(object? sender, RoutedEventArgs args) => MoveMatch(-1);
    private void NextMatch(object? sender, RoutedEventArgs args) => MoveMatch(1);
    private void FitWidth(object? sender, RoutedEventArgs args) => Zoom(0);
    private void ActualSize(object? sender, RoutedEventArgs args) => Zoom(1);
    private void ZoomOut(object? sender, RoutedEventArgs args) => Zoom(Math.Max(.25, EffectiveZoom / 1.25));
    private void ZoomIn(object? sender, RoutedEventArgs args) => Zoom(Math.Min(4, EffectiveZoom * 1.25));
    private double EffectiveZoom => _zoom == 0 ? _width / 794 : _zoom;

    private void Zoom(double scale)
    {
        int page = At(SourceScroll.Offset.Y + SourceScroll.Viewport.Height / 2);
        _zoom = scale;
        ResetLayout();
        _pending = page;
    }

    private void ResetLayout()
    {
        foreach (var tile in _visible.Values) tile.Dispose();
        _visible.Clear();
        SourceCanvas.Children.Clear();
        _width = Math.Max(80, SourceScroll.Bounds.Width - 36);
        int count = _source?.Blocks.Count ?? 0;
        _heights = new double[count];
        Array.Fill(_heights, Pdf ? EffectiveZoom * 1123 + 12 : 42);
        _tops = new double[count + 1];
        _destination = null;
        _dirty = 0;
        _pending = _source?.Target;
        Reflow();
        QueueLayout();
    }

    private void Reflow()
    {
        for (int i = _dirty; i < _heights.Length; i++) _tops[i + 1] = _tops[i] + _heights[i];
        _dirty = _heights.Length;
        SourceCanvas.Height = _tops[^1];
        SourceCanvas.Width = Math.Max(_width, _visible.Values.Select(t => t.Host.Width).DefaultIfEmpty().Max()) + 32;
        foreach (var (index, tile) in _visible) Canvas.SetTop(tile.Host, _tops[index]);
    }

    internal bool TargetVisible
    {
        get
        {
            if (_source is not { } source || _pending.HasValue ||
                !_visible.TryGetValue(source.Target, out var tile) || !tile.Ready || tile.Anchor is null) return false;
            double y = _tops[source.Target] + tile.Anchor(null) - SourceScroll.Offset.Y;
            return y >= 0 && y <= SourceScroll.Viewport.Height;
        }
    }

    private int At(double y)
    {
        int i = Array.BinarySearch(_tops, y);
        return Math.Clamp(i < 0 ? ~i - 1 : i, 0, Math.Max(0, _heights.Length - 1));
    }

    private void QueueLayout()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queued = false;
            Realize();
        }, DispatcherPriority.Loaded);
    }

    private void Realize()
    {
        if (_source is not { } source || _heights.Length == 0 || SourceScroll.Bounds.Height <= 0) return;
        Reflow();
        double height = SourceScroll.Bounds.Height;
        var target = _pending;
        double y = target is int n ? Math.Max(0, _tops[n] + (_heights[n] - height) / 2) : SourceScroll.Offset.Y;
        int first = Math.Max(0, At(y) - 1);
        int last = Math.Min(_heights.Length - 1, At(y + height) + 1);
        foreach (int i in _visible.Keys.Where(i => i < first || i > last).ToArray())
        {
            var old = _visible[i];
            _visible.Remove(i);
            SourceCanvas.Children.Remove(old.Host);
            old.Dispose();
        }
        for (int i = first; i <= last; i++)
        {
            if (_visible.ContainsKey(i)) continue;
            var tile = new Tile();
            _visible.Add(i, tile);
            tile.Host.Width = Pdf ? EffectiveZoom * 794 : _width;
            Canvas.SetLeft(tile.Host, 16);
            SourceCanvas.Children.Add(tile.Host);
            _model!.TrackPreviewWork(PopulateAsync(source, i, tile));
        }

        Reflow();
        if (target is not int index || !_visible.TryGetValue(index, out var item)) return;
        double center = _heights[index] / 2;
        if (item.Ready)
        {
            center = item.Anchor?.Invoke(_destination) ?? center;
            if (!_visible.Any(pair => pair.Key < index && !pair.Value.Ready)) _pending = null;
        }
        double offset = Math.Max(0, _tops[index] + center - height / 2);
        Dispatcher.UIThread.Post(() =>
        {
            if (_source == source && !item.Token.IsCancellationRequested)
                SourceScroll.Offset = new(Math.Max(0, item.HorizontalAnchor - SourceScroll.Viewport.Width / 2), offset);
        }, DispatcherPriority.Loaded);
    }

    private async Task PopulateAsync(DocumentPreview source, int index, Tile tile)
    {
        var token = tile.Token;
        bool table = false;
        try
        {
            if (Pdf)
            {
                double width = tile.Host.Width * Dpi;
                double pixelsPerPoint = _zoom * Dpi * 96 / 72;
                var page = await Task.Run(() => tile.Page is { } cached
                    ? source.Highlight(cached, token) : source.Render(index, width, pixelsPerPoint, token), token);
                token.ThrowIfCancellationRequested();
                ShowPage(page, tile);
            }
            else
            {
                var (block, hits) = await Task.Run(() =>
                {
                    if (tile.Paragraph is { } cached) return cached;
                    var item = source.Blocks[index];
                    return (item, source.Find(index, item.Text, token));
                }, token);
                tile.Paragraph = (block, hits);
                table = block.Kind == BlockKind.TableRow;
                token.ThrowIfCancellationRequested();
                var stack = new StackPanel { Spacing = 6 };
                tile.Host.Child = stack;
                if (block.Style?.PageBreak == true)
                    stack.Children.Add(new Border { Height = 2, Background = Brushes.Gray, Margin = new(0, 10) });
                if (block.Text.Length > 0) stack.Children.Add(Paragraph(source, block, hits, tile));
                foreach (string reference in block.Style?.Images ?? [])
                {
                    try
                    {
                        double dpi = Dpi;
                        int pixels = (int)(_width * dpi);
                        await Decoders.WaitAsync(token);
                        Bitmap bitmap;
                        try
                        {
                            bitmap = await Task.Run(() =>
                            {
                                using var stream = source.OpenImage(reference, token);
                                return DecodeImage(stream, pixels, token);
                            }, token);
                        }
                        finally { Decoders.Release(); }
                        if (token.IsCancellationRequested) { bitmap.Dispose(); return; }
                        tile.Images.Add(bitmap);
                        stack.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 520,
                            MaxWidth = bitmap.PixelSize.Width / dpi, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left });
                    }
                    catch (NotSupportedException exception)
                    {
                        stack.Children.Add(new TextBlock
                        {
                            Text = _model?.Text[exception is FigureTooLargeException ? "FigureTooLarge" : "UnsupportedFigure"], Margin = new(8), TextWrapping = TextWrapping.Wrap
                        });
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { stack.Children.Add(Error()); }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception) { if (!token.IsCancellationRequested) tile.Host.Child = Error(); }
        if (token.IsCancellationRequested) return;
        tile.Host.Measure(new Size(tile.Host.Width, double.PositiveInfinity));
        _heights[index] = Math.Max(10, tile.Host.DesiredSize.Height + (table ? 0 : 10));
        _dirty = Math.Min(index, _dirty);
        tile.Ready = true;
        QueueLayout();
    }

    internal static Bitmap DecodeImage(Stream stream, int pixels, CancellationToken token)
    {
        // Placeable/standard WMF and EMF have no Skia decoder. Distinguish them
        // from a damaged raster image, which retains the normal block error.
        Span<byte> header = stackalloc byte[44];
        int bytes = (int)Math.Min(stream.Length, header.Length);
        stream.ReadExactly(header[..bytes]);
        stream.Position = 0;
        if (bytes >= 4 && (header[..4].SequenceEqual("\u0001\0\u0009\0"u8) ||
            header[..4].SequenceEqual("\u0002\0\u0009\0"u8) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x9AC6CDD7 ||
            bytes >= 44 && header[40..44].SequenceEqual(" EMF"u8)))
            throw new NotSupportedException();

        using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKManagedStream(stream, false))
            ?? throw new InvalidDataException();
        var info = codec.Info;
        double scale = Math.Min(1, Math.Min(Math.Clamp(pixels, 1, 1600) / (double)info.Width,
            Math.Min(8192d / info.Height, Math.Sqrt(4_000_000d / info.Width / info.Height))));
        int width = Math.Max(1, (int)(info.Width * scale)), height = Math.Max(1, (int)(info.Height * scale));
        token.ThrowIfCancellationRequested();
        var size = codec.GetScaledDimensions((float)scale);
        if ((long)size.Width * size.Height > 4_000_000)
        {
            if (codec.EncodedFormat != SkiaSharp.SKEncodedImageFormat.Png) throw new NotSupportedException();
            return LargePng.Decode(stream, info, width, height, token);
        }
        var native = new SkiaSharp.SKImageInfo(size.Width, size.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        using var decoded = new SkiaSharp.SKBitmap(native);
        if (codec.GetPixels(native, decoded.GetPixels()) != SkiaSharp.SKCodecResult.Success)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        using var resized = size.Width == width && size.Height == height ? null :
            decoded.Resize(native.WithSize(width, height), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear))
                ?? throw new InvalidDataException();
        var image = resized ?? decoded;
        return new Bitmap(Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul,
            image.GetPixels(), new PixelSize(image.Width, image.Height), new Vector(96, 96), image.RowBytes);
    }

    private TextBlock Error() => new() { Text = _model?.Text["BlockFailed"], Margin = new(8) };

    private sealed class Tile : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        public CancellationToken Token { get; }
        public Tile() => Token = _stop.Token;
        public Border Host { get; } = new();
        public List<Bitmap> Images { get; } = [];
        public PreviewPage? Page { get; set; }
        public (PreviewBlock Block, PreviewMatch[] Hits)? Paragraph { get; set; }
        public bool Ready { get; set; }
        public double HorizontalAnchor { get; set; }
        public Func<PreviewMatch?, double>? Anchor { get; set; }
        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
            foreach (var image in Images) image.Dispose();
        }
    }
}
