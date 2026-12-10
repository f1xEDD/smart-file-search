using AwesomeAssertions;
using SmartFileSearch.Core.Text;
using Xunit;

namespace SmartFileSearch.UnitTests.Core.Text;

public sealed class SentenceSplitterTests
{
    [Theory]
    [Trait("AC", "AC-09")]
    [InlineData("Здесь т.е. пример, т.к. это тест, и т.д. дальше, т.п. тоже, и др. слова. Готово!", "Готово!")]
    [InlineData("В г. Москве на стр. 5 есть рис. 3, ст. 4 и п. 7 за 2020–2021 гг. выпуска. Конец.", "Конец.")]
    [InlineData("Это т. е. один случай, т. к. другого нет. Следующий.", "Следующий.")]
    [InlineData("Mr. Smith and Dr. Brown compared e.g. London vs. Paris, i.e. Fig. 2 and No. 7 etc. in the report. Done.", "Done.")]
    [InlineData("А. С. Пушкин и J. R. R. Tolkien упомянуты здесь. Далее.", "Далее.")]
    [InlineData("Use v2.3.1 at 192.168.0.1 and enter 3.14 or 1,5. Continue.", "Continue.")]
    [InlineData("Он сказал: «Да?!» Потом ушёл.", "Потом ушёл.")]
    [InlineData("Check [the result (again!)] Then stop.", "Then stop.")]
    [InlineData("Wait... please wait… Now go.", "Now go.")]
    [InlineData("First; Second.", "Second.")]
    [InlineData("1. Start here.\n  2. Continue there.", "2. Continue there.")]
    public void Split_ProtectedPeriodsAndTerminators_PreservesExpectedRanges(string text, string second)
    {
        var secondStart = text.LastIndexOf(second, StringComparison.Ordinal);
        var ranges = SentenceSplitter.Split(text).ToArray();

        ranges.Should().Equal(0..text[..secondStart].TrimEnd().Length, secondStart..text.Length);
        ranges.Select(range => text[range]).Should().Equal(text[..secondStart].TrimEnd(), second);
    }

    [Fact]
    [Trait("AC", "AC-09")]
    public void Split_WhitespaceAndUnterminatedTail_YieldsOnlyNonWhitespaceRanges()
    {
        const string text = " \tПервая.\r\n  Second without a terminator \t";
        var ranges = SentenceSplitter.Split(text).ToArray();

        ranges.Select(range => text[range]).Should().Equal("Первая.", "Second without a terminator");
        text[..ranges[0].Start.Value].Should().Be(" \t");
        text[ranges[0].End.Value..ranges[1].Start.Value].Should().Be("\r\n  ");
        text[ranges[1].End.Value..].Should().Be(" \t");
        SentenceSplitter.Split(" \r\n").Should().BeEmpty();
        SentenceSplitter.Split(string.Empty).Should().BeEmpty();
    }
}

