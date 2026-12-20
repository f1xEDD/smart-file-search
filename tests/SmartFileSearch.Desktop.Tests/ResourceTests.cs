using System.Collections;
using System.Globalization;
using System.Resources;
using Avalonia.Media;
using Avalonia.Styling;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Desktop.Resources;
using Xunit;

namespace SmartFileSearch.Desktop.Tests;

public sealed class ResourceTests(HeadlessFixture fixture)
{
    private static readonly string[] TextTokens = ["Ink", "Ink2", "Muted", "Warn", "Accent"];
    private static readonly string[] WhiteTextFills = ["AccentFill", "PdfAvatar", "DocxAvatar", "MdAvatar", "TxtAvatar"];

    [Fact]
    [Trait("AC", "AC-16")]
    public void ReadResources_EnglishAndRussian_HaveSameNonEmptyKeys()
    {
        var manager = new ResourceManager("SmartFileSearch.Desktop.Resources.Strings", typeof(LocalizedText).Assembly);
        var english = Read(CultureInfo.InvariantCulture);
        var russian = Read(CultureInfo.GetCultureInfo("ru"));
        Assert.NotEmpty(english);
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), russian.Keys.Order(StringComparer.Ordinal));
        Assert.All(english.Concat(russian), entry => Assert.False(string.IsNullOrWhiteSpace(entry.Value), entry.Key));
        return;

        Dictionary<string, string> Read(CultureInfo culture) => Assert.IsType<ResourceSet>(
                manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false), exactMatch: false)
            .Cast<DictionaryEntry>().ToDictionary(item => (string)item.Key, item => Assert.IsType<string>(item.Value));
    }

    [Theory]
    [InlineData(AppLanguage.En, "Search results")]
    [InlineData(AppLanguage.Ru, "Результаты поиска")]
    public void ReadResources_SearchResultsList_HasLocalizedAccessibleName(AppLanguage language, string expected) =>
        Assert.Equal(expected, new LocalizedText(language)["SearchResultsList"]);

    [Fact]
    public Task CheckContrast_TextAndBackgroundTokens_ReachWcagAAInBothThemes() => fixture.Session.Dispatch(() =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var desk = Get("Desk", theme);
            var side = Composite(Get("Side", theme), desk);
            var sideSolid = Get("SideSolid", theme);
            var content = Get("Content", theme);
            var grouped = Get("GroupedBg", theme);
            var bar = Composite(Get("Bar", theme), desk);
            foreach (var text in TextTokens)
            {
                Check(theme, text, "Content", content);
                Check(theme, text, "Side", side);
                Check(theme, text, "SideSolid", sideSolid);
                Check(theme, text, "GroupedBg", grouped);
            }

            foreach (var (name, surface) in new[] { ("Side", side), ("SideSolid", sideSolid) })
            {
                Check(theme, "Ink", $"Field on {name}", Composite(Get("Field", theme), surface));
                Check(theme, "Muted", $"Field on {name}", Composite(Get("Field", theme), surface));
                Check(theme, "Muted", $"SelSide on {name}", Composite(Get("SelSide", theme), surface));
                Check(theme, "Warn", $"SelSide on {name}", Composite(Get("SelSide", theme), surface));
            }

            Check(theme, "Ink", "Bar", bar);
            Check(theme, "Muted", "Field on Bar", Composite(Get("Field", theme), bar));
            Check(theme, "Muted", "Field on GroupedBg", Composite(Get("Field", theme), grouped));
            Check(theme, "Ink", "Thumb", Get("Thumb", theme));
            Check(theme, "Danger", "Field on Content", Composite(Get("Field", theme), content));
            Check(theme, "Danger", "GroupedBg", grouped);
            Check(theme, "Danger", "SelSide on Content", Composite(Get("SelSide", theme), content));
            Check(theme, "MarkInk", "Mark on Content", Composite(Get("Mark", theme), content));
            Check(theme, "MarkInk", "Mark on selected result", Composite(Get("Mark", theme), grouped));
            var hoveredResult = Composite(Get("SelSide", theme), content);
            Check(theme, "MarkInk", "Mark on hovered result", Composite(Get("Mark", theme), hoveredResult));
            Check(theme, "Ink2", "Hovered result", hoveredResult);
            Check(theme, "Muted", "Hovered result", hoveredResult);
            foreach (var fill in WhiteTextFills)
            {
                Check(theme, "White", fill, Get(fill, theme));
            }
        }
    }, TestContext.Current.CancellationToken);

    [Fact]
    public Task CheckContrast_FocusRingAndBackgroundTokens_ReachThreeToOneInBothThemes() => fixture.Session.Dispatch(() =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            Assert.Equal(Get("Accent", theme), Get("Ring", theme));
            Assert.Equal(255, Get("Ring", theme).A);
            Check(theme, "Ring", "Content", Get("Content", theme), 3);
            Check(theme, "Ring", "Side over Desk", Composite(Get("Side", theme), Get("Desk", theme)), 3);
            Check(theme, "Ring", "SideSolid", Get("SideSolid", theme), 3);
            Check(theme, "Ring", "GroupedBg", Get("GroupedBg", theme), 3);
            Check(theme, "Accent", "Relevance bars on Content", Get("Content", theme), 3);
            Check(theme, "Accent", "Relevance bars on GroupedBg", Get("GroupedBg", theme), 3);
            Check(theme, "White", "AccentFill", Get("AccentFill", theme), 3);
        }
    }, TestContext.Current.CancellationToken);

    private static void Check(ThemeVariant theme, string foreground, string background, Color surface, double minimum = 4.5)
    {
        double foregroundLuminance = Luminance(Get(foreground, theme));
        double surfaceLuminance = Luminance(surface);
        double ratio = (Math.Max(foregroundLuminance, surfaceLuminance) + 0.05) /
            (Math.Min(foregroundLuminance, surfaceLuminance) + 0.05);
        Assert.True(ratio >= minimum, $"{theme}: {foreground} on {background} = {ratio:F3}:1");
    }

    private static Color Get(string key, ThemeVariant theme)
    {
        Assert.True(Avalonia.Application.Current!.TryGetResource(key, theme, out var brush), key);
        return Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    }

    private static Color Composite(Color foreground, Color background)
    {
        double alpha = foreground.A / 255.0;
        return Color.FromRgb(Blend(foreground.R, background.R), Blend(foreground.G, background.G),
            Blend(foreground.B, background.B));

        byte Blend(byte top, byte bottom) => (byte)Math.Round(top * alpha + bottom * (1 - alpha));
    }

    private static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

    private static double Linear(byte value)
    {
        double channel = value / 255.0;
        return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
    }
}
