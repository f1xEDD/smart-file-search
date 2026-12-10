using AwesomeAssertions;
using Lucene.Net.Search;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Indexing;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Query;

public sealed class CandidateQueryTests
{
    [Fact]
    public void Build_WeightedExpansions_UsesTheirEffectiveWeightsAndKeepsDefaultOrder()
    {
        var options = new SearchOptions();
        var concept = new Concept("running", ConceptKind.Term, false,
        [
            new("running", MatchKind.Exact, options.ExactWeight),
            new("run", MatchKind.Morphological, options.MorphologicalWeight),
            new("jog", MatchKind.Synonym, options.SynonymWeight),
            new("runner", MatchKind.Abbreviation, options.AbbreviationWeight),
            new("course", MatchKind.Translation, options.TranslationWeight),
            new("ruining", MatchKind.Typo, options.TypoWeight),
            new("sprint", MatchKind.Related, options.RelatedWeight),
            new("running", MatchKind.Partial, options.PartialWeight),
            new("dash", MatchKind.Related, 0.97)
        ]);

        var query = (BooleanQuery)CandidateQuery.Build(new ParsedQuery([concept], [], []), SearchMode.Smart, options,
            TestContext.Current.CancellationToken);
        var body = (DisjunctionMaxQuery)query.Clauses[0].Query;
        float ExactBoost(string term) => body.Disjuncts.OfType<TermQuery>()
            .Single(form => form.Term.Field == SearchFields.Exact && form.Term.Text == term).Boost;
        var morph = body.Disjuncts.OfType<TermQuery>()
            .Single(form => form.Term.Field == SearchFields.Stem && form.Term.Text == "run");
        var partial = body.Disjuncts.OfType<BooleanQuery>().Single();
        float[] boosts = [ExactBoost("running"), morph.Boost, ExactBoost("jog"), ExactBoost("runner"),
            ExactBoost("course"), ExactBoost("ruining"), ExactBoost("sprint"), partial.Boost];

        boosts.Should().Equal(1f, 0.9f, 0.8f, 0.8f, 0.75f, 0.6f, 0.5f, 0.3f);
        ExactBoost("dash").Should().Be(0.97f);
        body.Disjuncts.OfType<TermQuery>().Where(form => form.Term.Text == "dash").Should()
            .HaveCount(3).And.OnlyContain(form => form.Boost == 0.97f);
    }

    [Fact]
    public void Build_SmartHeadingForms_AddsSeparateShouldClauseAtHalfBoost()
    {
        var concept = new Concept("payments", ConceptKind.Term, false,
            [new("payments", MatchKind.Exact, 1.0), new("payment", MatchKind.Morphological, 0.9)]);

        var query = (BooleanQuery)CandidateQuery.Build(new ParsedQuery([concept], [], []), SearchMode.Smart,
            new SearchOptions(), TestContext.Current.CancellationToken);

        query.Clauses.Should().HaveCount(2).And.OnlyContain(clause => clause.Occur == Occur.SHOULD);
        var body = (DisjunctionMaxQuery)query.Clauses[0].Query;
        body.Disjuncts.Cast<TermQuery>().Should().OnlyContain(term => term.Term.Field == SearchFields.Exact ||
            term.Term.Field == SearchFields.Stem || term.Term.Field == SearchFields.Lemma);
        var headings = (BooleanQuery)query.Clauses[1].Query;
        headings.Boost.Should().Be(0.5f);
        headings.Clauses.Select(clause => ((TermQuery)clause.Query).Term.Field).Should()
            .Equal(SearchFields.Heading, SearchFields.HeadingLemma);
    }
}
