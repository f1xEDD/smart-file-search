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
    [InlineData("First; Second. Third.", "Third.")]
    [InlineData("1. Start here.\n  2. Continue there.", "2. Continue there.")]
    public void Split_ProtectedPeriodsAndTerminators_PreservesExpectedRanges(string text, string second)
    {
        var secondStart = text.LastIndexOf(second, StringComparison.Ordinal);
        var ranges = SentenceSplitter.Split(text).ToArray();

        ranges.Should().Equal(0..text[..secondStart].TrimEnd().Length, secondStart..text.Length);
        ranges.Select(range => text[range]).Should().Equal(text[..secondStart].TrimEnd(), second);
    }

    [Theory]
    [InlineData("См. пример.")]
    [InlineData("Ср. с примером.")]
    [InlineData("Подойдёт, напр. Москва.")]
    [InlineData("Это т.н. проблема.")]
    [InlineData("Это т. н. проблема.")]
    [InlineData("Парк им. Горького.")]
    [InlineData("Это ул. Ленина, д. 10.")]
    [InlineData("Это д. 10.")]
    [InlineData("Цена 50 руб. за штуку.")]
    [InlineData("Цена 30 коп. за штуку.")]
    [InlineData("Больше 5 тыс. штук.")]
    [InlineData("Больше 5 млн. штук.")]
    [InlineData("Больше 5 млрд. штук.")]
    [InlineData("Около 5 ч. утра.")]
    [InlineData("Около 5 мин. времени.")]
    [InlineData("Данные IX–X вв. сохранились.")]
    [InlineData("Это произошло до н.э. в Египте.")]
    [InlineData("Prof. Smith arrived.")]
    [InlineData("Mrs. Jones arrived.")]
    [InlineData("Ms. Jones arrived.")]
    [InlineData("Smith Jr. arrived.")]
    [InlineData("Smith Sr. arrived.")]
    [InlineData("St. Petersburg is cold.")]
    [InlineData("Acme Inc. published a report.")]
    [InlineData("Acme Ltd. published a report.")]
    [InlineData("Acme Co. published a report.")]
    [InlineData("Smith et al. published a report.")]
    [InlineData("About approx. 5 people.")]
    [InlineData("Jan. 5 was cold.")]
    [InlineData("Feb. 5 was cold.")]
    [InlineData("Mar. 5 was cold.")]
    [InlineData("Apr. 5 was cold.")]
    [InlineData("May. 5 was cold.")]
    [InlineData("Jun. 5 was cold.")]
    [InlineData("Jul. 5 was cold.")]
    [InlineData("Aug. 5 was cold.")]
    [InlineData("Sep. 5 was cold.")]
    [InlineData("Sept. 5 was cold.")]
    [InlineData("Oct. 5 was cold.")]
    [InlineData("Nov. 5 was cold.")]
    [InlineData("Dec. 5 was cold.")]
    [InlineData("— Привет! — сказал он.")]
    [InlineData("— Неужели? — спросил он.")]
    [InlineData("— Подожди… — шепнул он.")]
    [InlineData("— Подожди... — шепнул он.")]
    [InlineData("Введение ........ 5.")]
    [InlineData("Введение .... 5.")]
    [InlineData("First; Second.")]
    [InlineData("A. S. Pushkin arrived.")]
    [Trait("AC", "AC-09")]
    public void Split_AbbreviationAttributionOrNonTerminator_KeepsSentenceTogether(string text)
    {
        SentenceSplitter.Split(text).Should().Equal(0..text.Length);
    }

    [Theory]
    [InlineData("Купили яблоки и т.д. Потом ушли.", "Потом ушли.")]
    [InlineData("Купили яблоки и т.п. Потом ушли.", "Потом ушли.")]
    [InlineData("Купили яблоки и т. д. Потом ушли.", "Потом ушли.")]
    [InlineData("Купили яблоки и т. п. Потом ушли.", "Потом ушли.")]
    [InlineData("Пришли Иванов и др. Потом ушли.", "Потом ушли.")]
    [InlineData("Bring apples etc. Then leave.", "Then leave.")]
    [InlineData("Вернулся в 2020 г. Потом уехал.", "Потом уехал.")]
    [InlineData("Документы за 2020–2021 гг. Потом продолжили.", "Потом продолжили.")]
    [InlineData("Plan B. Then start.", "Then start.")]
    [InlineData("I live in the U.S. Then I moved.", "Then I moved.")]
    [Trait("AC", "AC-09")]
    public void Split_ContextAllowsSentenceEnd_SplitsAfterPeriod(string text, string second)
    {
        var secondStart = text.LastIndexOf(second, StringComparison.Ordinal);

        SentenceSplitter.Split(text).Should().Equal(0..(secondStart - 1), secondStart..text.Length);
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

