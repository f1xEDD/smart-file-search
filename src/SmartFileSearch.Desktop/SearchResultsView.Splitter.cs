using Avalonia.Input;
using SmartFileSearch.Application.Settings;

namespace SmartFileSearch.Desktop;

public sealed partial class SearchResultsView
{
    private (double Y, double Height)? _dragStart;

    private int ClampHeight(double height) =>
        (int)Math.Clamp(Math.Round(height), 80, Math.Max(80, Math.Floor(Bounds.Height * .6)));

    private void RefreshAnswerHeight()
    {
        if (_dragStart is null && _model is { } model)
            AnswerBlock.MaxHeight = ClampHeight(model.AnswerHeight);
    }

    private void InitializeSplitter()
    {
        SizeChanged += (_, _) => RefreshAnswerHeight();
        AnswerSplitter.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _model is null) return;
            AnswerSplitter.Focus();
            args.Handled = true;
            if (args.ClickCount == 2)
            {
                _model.AnswerHeight = new AppSettings().AnswerHeight;
                RefreshAnswerHeight();
                return;
            }

            _dragStart = (args.GetPosition(this).Y, AnswerBlock.Bounds.Height);
            args.Pointer.Capture(AnswerSplitter);
        };
        AnswerSplitter.PointerMoved += (_, args) =>
        {
            if (_dragStart is not { } start || _model is null) return;
            double delta = args.GetPosition(this).Y - start.Y;
            AnswerBlock.MaxHeight = ClampHeight(delta == 0 ? _model.AnswerHeight : start.Height + delta);
        };
        AnswerSplitter.PointerReleased += (_, args) =>
        {
            if (_dragStart is not { } start) return;
            _dragStart = null;
            double delta = args.GetPosition(this).Y - start.Y;
            if (_model is not null && delta != 0)
                _model.AnswerHeight = ClampHeight(start.Height + delta);
            args.Pointer.Capture(null);
        };
        AnswerSplitter.PointerCaptureLost += (_, _) =>
        {
            _dragStart = null;
            RefreshAnswerHeight();
        };
        AnswerSplitter.KeyDown += (_, args) =>
        {
            if (_model is null || args.Key is not (Key.Up or Key.Down)) return;
            _model.AnswerHeight = (int)Math.Clamp((long)_model.AnswerHeight + (args.Key == Key.Up ? -8 : 8), 80, int.MaxValue);
            args.Handled = true;
        };
    }
}
