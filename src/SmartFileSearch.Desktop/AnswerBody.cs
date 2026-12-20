using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using SmartFileSearch.Application.Answers;

namespace SmartFileSearch.Desktop;

public sealed class AnswerBody : TextBlock
{
    protected override Type StyleKeyOverride => typeof(TextBlock);

    public static readonly StyledProperty<string> BodyProperty =
        AvaloniaProperty.Register<AnswerBody, string>(nameof(Body), string.Empty);
    public static readonly StyledProperty<IReadOnlyList<AnswerCitation>?> CitationsProperty =
        AvaloniaProperty.Register<AnswerBody, IReadOnlyList<AnswerCitation>?>(nameof(Citations));
    public static readonly StyledProperty<ICommand?> OpenCitationProperty =
        AvaloniaProperty.Register<AnswerBody, ICommand?>(nameof(OpenCitation));

    public string Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    public IReadOnlyList<AnswerCitation>? Citations
    {
        get => GetValue(CitationsProperty);
        set => SetValue(CitationsProperty, value);
    }

    public ICommand? OpenCitation
    {
        get => GetValue(OpenCitationProperty);
        set => SetValue(OpenCitationProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty || change.Property == CitationsProperty || change.Property == OpenCitationProperty)
        {
            RefreshInlines();
        }
    }

    private void RefreshInlines()
    {
        var inlines = Inlines ??= [];
        inlines.Clear();
        if (Citations is not { Count: > 0 } citations)
        {
            inlines.Add(new Run(Body));
            return;
        }

        int start = 0;
        for (int position = 0; position < Body.Length; position++)
        {
            if (Body[position] != '[')
            {
                continue;
            }

            var citation = citations.FirstOrDefault(item =>
                Body.AsSpan(position).StartsWith(CitationLabel(item), StringComparison.Ordinal));
            if (citation is null)
            {
                continue;
            }

            string label = CitationLabel(citation);
            inlines.Add(new Run(Body[start..position]));
            inlines.Add(new InlineUIContainer
            {
                Child = new Button
                {
                    Content = label,
                    Command = OpenCitation,
                    CommandParameter = citation,
                    Classes = { "answerCitation" }
                }
            });
            start = position + label.Length;
            position = start - 1;
        }
        inlines.Add(new Run(Body[start..]));
    }

    private static string CitationLabel(AnswerCitation citation) => FormattableString.Invariant($"[{citation.Number}]");
}
