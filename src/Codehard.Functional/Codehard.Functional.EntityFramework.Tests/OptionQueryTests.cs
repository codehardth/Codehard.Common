using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Codehard.Functional.EntityFramework.Tests;

public partial class OptionQueryTests : IDisposable
{
    private readonly OptionsContext db = new();
    private IQueryable<Sample> Rows => db.Set<Sample>();

    public OptionQueryTests()
    {
        if (db.Database.IsSqlite()) db.Database.OpenConnection();
        db.Database.EnsureCreated();
        // Dispose the context to roll back each test on the shared service database.
        db.Database.BeginTransaction();
        db.AddRange(
            new Sample(1, null, null, null, null),
            new Sample(2, 0, "", Guid.Empty, 0m),
            new Sample(3, 42, "ABC", Guid.NewGuid(), 1.5m));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task NoneAndSomeDefaultAreDifferentRows()
    {
        var none = Rows.Where(x => x.Score == Option<int>.None).Select(x => x.Id);
        Assert.Contains("IS NULL", none.ToQueryString());
        Assert.Equal(1, await none.SingleAsync());
        Assert.Equal(2, await Rows.Where(x => x.Score == 0).Select(x => x.Id).SingleAsync());
        Assert.Equal(2, await Rows.CountAsync(x => x.Score.IsSome));
        Assert.Equal(1, await Rows.CountAsync(x => x.Score.IsNone));
        Assert.Equal(1, await Rows.CountAsync(x => x.Score == Prelude.None));
    }

    [Fact]
    public void NonPrimitiveStructsUseNullableColumns()
    {
        var query = Rows.Where(x => x.Token.IsSome && x.Price.IsSome);
        Assert.Contains("IS NOT NULL", query.ToQueryString());
        Assert.Equal(new[] { 2, 3 }, query.OrderBy(x => x.Id).Select(x => x.Id).ToArray());
        Assert.Equal(2, Rows.Single(x => x.Token == Guid.Empty && x.Price == 0m).Id);
        Assert.Equal(1, Rows.Single(x => x.Price == Option<decimal>.None).Id);
    }

    [Fact]
    public void CapturedOptionIsReadOnEachExecution()
    {
        Option<int> wanted = 42;
        var query = Rows.Where(x => x.Score == wanted).Select(x => x.Id);
        Assert.Contains("@", query.ToQueryString());
        Assert.Equal(3, query.Single());
        wanted = Option<int>.None;
        Assert.Equal(1, query.Single());
        wanted = 0;
        Assert.Equal(2, query.Single());
        Assert.Equal(2, Rows.Count(x => wanted != x.Score));
    }

    [Fact]
    public void ScalarCaptureAndIfNoneTranslateToSql()
    {
        var score = 42;
        var query = Rows.Where(x => x.Score == score);
        Assert.Equal(3, query.Single().Id);
        score = 0;
        Assert.Equal(2, query.Single().Id);
        var fallback = Rows.Where(x => x.Score.IfNone(-1) < 0);
        Assert.Contains("COALESCE", fallback.ToQueryString());
        Assert.Equal(1, fallback.Single().Id);
    }

    [Fact]
    public void StringFunctionsPreserveNoneWhenNegated()
    {
        var prefix = "A";
        var name = "ABC";
        Assert.Equal(3, Rows.Single(x => x.Name == name).Id);
        Assert.Equal(3, Rows.Single(x => EF.Functions.StartsWith(x.Name, prefix)).Id);
        Assert.Equal(2, Rows.Count(x => !EF.Functions.Contains(x.Name, "B")));
        Assert.Equal(1, Rows.Count(x => EF.Functions.ToLower(x.Name) == "abc"));
        Assert.Equal(1, Rows.Count(x => x.Name.IsNone));
    }

    [Fact]
    public void OrderAndProjectionKeepOptionType()
    {
        var query = Rows.OrderByDescending(x => x.Score).Select(x => x.Score);
        Assert.Contains("ORDER BY", query.ToQueryString());
        Assert.Equal(new[] { Option.Some(42), Option.Some(0), Option<int>.None }, query.ToArray());
        Assert.Equal(1, Rows.OrderBy(x => x.Score).First().Id);
        Assert.Equal(3, Rows.OrderBy(x => x.Id % 2).ThenBy(x => x.Score).Last().Id);
    }

    [Fact]
    public void ComparisonFollowsOptionOrdering()
    {
        Assert.Equal(2, Rows.Count(x => x.Score < 42));
        Assert.Equal(2, Rows.Count(x => x.Score > Option<int>.None));
        Assert.Equal(1, Rows.Count(x => x.Score <= Option<int>.None));
        Assert.Equal(3, Rows.Count(x => x.Score >= Option<int>.None));
    }

    [Fact]
    public void MatchBranchesTranslateToCase()
    {
        var offset = 5;
        var query = Rows.Where(x => x.Score.Match(n => n + offset, -1) == 5);
        Assert.Contains("CASE", query.ToQueryString());
        Assert.Equal(2, query.Single().Id);
        Assert.Equal(1, Rows.Single(x => x.Name.Match(n => n.Length, -1) < 0).Id);
    }

    [Fact]
    public void ExistsAndForAllHaveDifferentResultsForNone()
    {
        Assert.Equal(1, Rows.Count(x => x.Score.Exists(n => n > 0)));
        Assert.Equal(2, Rows.Count(x => x.Score.ForAll(n => n > 0)));
        Assert.Equal(1, Rows.Count(x => x.Name.Exists(s => s.StartsWith("A"))));
    }

    [Fact]
    public void SelfJoinUsesTheOwnerOfEachMember()
    {
        var query = from a in Rows
                    join b in Rows on a.Id equals b.Id
                    where a.Score == b.Score && b.Name.IsSome
                    select a.Id;
        Assert.Equal(new[] { 2, 3 }, query.OrderBy(id => id).ToArray());
    }

    [Fact]
    public async Task MapAndExistsFilterInSql()
    {
        var suffix = "bc";
        var query = Rows.Where(x => x.Name.Map(s => s.ToLower()).Exists(s => s.EndsWith(suffix)))
            .Select(x => x.Id);
        Assert.Contains("lower(", query.ToQueryString().ToLowerInvariant());
        Assert.Equal(3, await query.SingleAsync());
        suffix = "x";
        Assert.Empty(await query.ToListAsync());
    }

    [Fact]
    public void DecimalMapAndIfNoneAreComputedInSql()
    {
        var query = Rows.OrderBy(x => x.Id).Select(x => x.Price.Map(p => p * 0.1m).IfNone(-1m));
        Assert.Contains("COALESCE", query.ToQueryString());
        Assert.Equal(new[] { -1m, 0m, 0.15m }, query.ToArray());
    }

    [Fact]
    public void MapPreservesNoneAcrossTypeChangesAndConstantResults()
    {
        var query = Rows.OrderBy(x => x.Id).Select(x => x.Name.Map(s => s.Length).Map(n => n + 1));
        Assert.Contains(db.Database.IsSqlServer() ? "len(" : "length(", query.ToQueryString().ToLowerInvariant());
        Assert.Equal(new[] { Option<int>.None, Option.Some(1), Option.Some(4) }, query.ToArray());
        Assert.Equal(1, Rows.Single(x => x.Score.Map(n => 0).IsNone).Id);
        Assert.Equal(2, Rows.Count(x => x.Score.Map(n => 0) == 0));
    }

    [Fact]
    public void FilterKeepsSomeZeroAndCanShortCircuitAChain()
    {
        var query = Rows.Where(x => x.Score.Filter(n => n < 10).Map(n => n + 1).IsSome);
        Assert.Equal(2, query.Single().Id);
        Assert.Equal(2, Rows.Count(x => x.Score.Filter(n => n > 0).ForAll(n => n < 10)));
        Assert.Equal(1, Rows.Count(x => x.Name.Where(s => s.Length > 0).Select(s => s.Length) == 3));
    }

    [Fact]
    public void BindPropagatesNoneFromTheSourceAndFromTheSelector()
    {
        var query = Rows.OrderBy(x => x.Id)
            .Select(x => x.Score.Bind(n => n == 0 ? Option<int>.None : Prelude.Some(n + 1)));
        Assert.Contains("CASE", query.ToQueryString());
        Assert.Equal(new[] { Option<int>.None, Option<int>.None, Option.Some(43) }, query.ToArray());
        Assert.Equal(2, Rows.Count(x => x.Score.Bind(n => Option.Some(0)) == 0));
    }

    [Fact]
    public void BindCanReadAnotherOptionAndReuseTheOuterParameter()
    {
        var query = Rows.Where(x => x.Score.Bind(n => x.Name.Map(s => n + s.Length)).Exists(sum => sum > 42));
        Assert.Equal(3, query.Single().Id);
        Assert.Equal(2, Rows.Single(x => x.Score.Bind(n => x.Name).IsSome && x.Name == "").Id);
    }

    [Fact]
    public void CapturedBindBranchIsReadEveryTime()
    {
        Option<int> fallback = 7;
        var query = Rows.OrderBy(x => x.Id)
            .Select(x => x.Score.Bind(n => n > 0 ? Prelude.Some(n) : fallback).IfNone(-1));
        Assert.Equal(new[] { -1, 7, 42 }, query.ToArray());
        fallback = Option<int>.None;
        Assert.Equal(new[] { -1, -1, 42 }, query.ToArray());
    }

    [Fact]
    public void ChainedOptionsSupportSortingAndMatch()
    {
        var query = Rows.OrderBy(x => x.Score.Map(n => -n)).Select(x => x.Id);
        Assert.Equal(new[] { 1, 3, 2 }, query.ToArray());
        Assert.Equal(3, Rows.Single(x => x.Name.Map(s => s.Length).Match(n => n * 2, -1) == 6).Id);
    }

    [Fact]
    public void QuerySyntaxRequiresBothOptionsToBePresent()
    {
        db.AddRange(new Sample(4, null, "ABC", null, null), new Sample(5, 42, null, null, null));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var query = Rows.Where(x =>
            (from score in x.Score
             from name in x.Name
             select score + name.Length).IsSome);
        Assert.Equal(new[] { 2, 3 }, query.OrderBy(x => x.Id).Select(x => x.Id).ToArray());

        var values = Rows.OrderBy(x => x.Id).Select(x =>
            (from score in x.Score
             from name in x.Name
             select score + name.Length).IfNone(-1));
        Assert.Contains("COALESCE", values.ToQueryString());
        Assert.Equal(new[] { -1, 0, 45, -1, -1 }, values.ToArray());
    }

    [Fact]
    public void OptionSelectAndMapProduceTheSameSqlAndResults()
    {
        var viaMap = Rows.Where(x => x.Name.Map(s => s.ToLower()).Exists(s => s.EndsWith("bc")))
            .Select(x => x.Id);
        var viaSelect = Rows.Where(x => x.Name.Select(s => s.ToLower()).Exists(s => s.EndsWith("bc")))
            .Select(x => x.Id);
        var viaWhere = Rows.Where(x => x.Name.Select(s => s.ToLower()).Where(s => s.EndsWith("bc")).IsSome)
            .Select(x => x.Id);

        Assert.Equal(viaMap.ToQueryString(), viaSelect.ToQueryString());
        Assert.Equal(3, viaMap.Single());
        Assert.Equal(3, viaSelect.Single());
        Assert.Equal(3, viaWhere.Single());
    }

    [Fact]
    public void FilterAndProjectInOneDatabaseQuery()
    {
        db.Add(new Sample(4, 0, "Test@CODEHARD.CO.TH", null, 100m));
        db.SaveChanges();
        db.ChangeTracker.Clear();
        var query = Rows
            .Where(x => x.Name.Map(email => email.ToLower()).Exists(s => s.EndsWith("@codehard.co.th")))
            .Select(x => new { x.Id, Discount = x.Price.Map(p => p * 0.1m).IfNone(0m) });
        var sql = query.ToQueryString();
        Assert.Contains("lower(", sql.ToLowerInvariant());
        Assert.Contains("COALESCE", sql);
        var match = query.Single();
        Assert.Equal(4, match.Id);
        Assert.Equal(10m, match.Discount);
    }

    [Fact]
    public async Task ToNullableSupportsSqlAggregatesGroupingAndNullKeys()
    {
        var values = Rows.Select(x => x.Score.ToNullable());
        Assert.Equal(0, await values.MinAsync());
        Assert.Equal(21d, await values.AverageAsync());
        Assert.Null(await Rows.Where(x => x.Id == 1).MinAsync(x => x.Score.ToNullable()));
        var groups = Rows.GroupBy(x => x.Score.ToNullable()).Select(g => new { g.Key, Count = g.Count() });
        Assert.Contains("GROUP BY", groups.ToQueryString());
        Assert.Equal(new int?[] { null, 0, 42 }, (await groups.ToListAsync()).Select(g => g.Key).Order());
        var joined = from a in Rows
                     join b in Rows on a.Score.ToNullable() equals b.Score.ToNullable()
                     select a.Id;
        Assert.Equal(new[] { 2, 3 }, await joined.OrderBy(id => id).ToListAsync());
    }

    [Fact]
    public void EqualsSupportsBothDirectionsAndRuntimeValues()
    {
        Option<int> wanted = 0;
        var q = Rows.Where(x => x.Score.Equals(wanted) && wanted.Equals(x.Score)).Select(x => x.Id);
        Assert.Equal(2, q.Single());
        wanted = Option<int>.None;
        Assert.Equal(1, q.Single());
        Assert.Equal(3, Rows.Count(x => x.Score.Equals(x.Score)));
        Assert.Equal(2, Rows.Single(x => x.Score.Equals(Prelude.Some(x.Id - 2))).Id);
        Assert.Equal(3, Rows.Single(x => x.Name.Equals(Option.Some("ABC"))).Id);
        Assert.Equal(3, Rows.Single(x => x.Score.Map(n => n + 1).Equals(43)).Id);
    }

    [Fact]
    public void ScalarAndRowDependentFallbacksStayInSql()
    {
        var fallback = -1;
        var values = Rows.OrderBy(x => x.Id).Select(x => x.Score.IfNone(fallback));
        Assert.Contains("COALESCE", values.ToQueryString());
        Assert.Equal(new[] { -1, 0, 42 }, values.ToArray());
        fallback = -2;
        Assert.Equal(new[] { -2, 0, 42 }, values.ToArray());
        Assert.Equal(1, Rows.Single(x => x.Score.IfNone(-1) < 0).Id);
        Assert.Equal(1, Rows.Single(x => x.Score.IfNone(() => -x.Id) < 0).Id);
        var query = Rows.Where(x => x.Name.Match(s => s.Length, () => -x.Id) < 0);
        Assert.Contains("CASE", query.ToQueryString());
        Assert.Equal(1, query.Single().Id);
        Assert.Equal(1, Rows.Single(x => x.Score.Match(n => n + 1, fallback) == -2).Id);
    }

    private sealed class Factory
    {
        public int Calls { get; private set; }
        public int Next() => 100 + ++Calls;
        public int Fail()
        {
            Calls++;
            throw new InvalidOperationException("Missing score");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalProjectionInvokesFactoryOncePerMissingRow(bool match)
    {
        db.AddRange(new Sample(4, null, null, null, null), new Sample(5, null, null, null, null),
            new Sample(6, null, null, null, null));
        await db.SaveChangesAsync();
        var factory = new Factory();
        var ordered = Rows.OrderBy(x => x.Id);
        var values = match
            ? ordered.Select(x => x.Score.Match(n => n, () => factory.Next()))
            : ordered.Select(x => x.Score.IfNone(() => factory.Next()));

        _ = values.ToQueryString();
        Assert.Equal(0, factory.Calls);
        Assert.Equal(new[] { 101, 0, 42, 102, 103, 104 }, await values.ToArrayAsync());
        Assert.Equal(4, factory.Calls);
        Assert.Equal(new[] { 105, 0, 42, 106, 107, 108 }, values.ToArray());
        Assert.Equal(8, factory.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FactoryRunsOnlyWhenAMissingValueIsMaterialized(bool match)
    {
        var factory = new Factory();
        IQueryable<int> Project(IQueryable<Sample> source) => match
            ? source.Select(x => x.Score.Match(n => n, () => factory.Fail()))
            : source.Select(x => x.Score.IfNone(() => factory.Fail()));

        Assert.Empty(Project(Rows.Where(x => x.Id < 0)).ToArray());
        Assert.Equal(new[] { 0, 42 }, Project(Rows.Where(x => x.Score.IsSome).OrderBy(x => x.Id)).ToArray());
        Assert.Equal(0, factory.Calls);
        var error = Assert.Throws<InvalidOperationException>(() => Project(Rows.Where(x => x.Score.IsNone)).Single());
        Assert.Equal("Missing score", error.Message);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public void OpaqueFactoriesAreNeverInvokedToTranslatePredicates()
    {
        var factory = new Factory();
        Assert.Throws<InvalidOperationException>(() =>
            Rows.Where(x => x.Score.IfNone(() => factory.Next()) > 0).ToQueryString());
        Assert.Throws<InvalidOperationException>(() =>
            Rows.Where(x => x.Score.Match(n => n, () => factory.Next()) > 0).ToQueryString());
        Assert.Throws<InvalidOperationException>(() =>
            Rows.Where(x => x.Score.IfNone(() => -1) < 0).ToQueryString());
        Assert.Equal(0, factory.Calls);
        Assert.Equal(new[] { -1, 0, 42 }, Rows.OrderBy(x => x.Id).Select(x => x.Score.IfNone(() => -1)).ToArray());
    }

    [Fact]
    public void DivisionAfterFilterGuardsEverySqlDivisor()
    {
        var query = Rows.OrderBy(x => x.Id).Select(x =>
            x.Score.Filter(n => n != 0).Map(n => 100 / n).Filter(n => n > 1).IfNone(-1));

        // SQLite returns NULL on division by zero. Results alone cannot detect unsafe SQL.
        var sql = query.ToQueryString();
        Assert.Contains(" / CASE", sql);
        Assert.DoesNotMatch(@" / (?!CASE\s+WHEN [^\r\n]*<> 0 THEN)", sql);
        Assert.Equal(new[] { -1, -1, 2 }, query.ToArray());
    }

    [Fact]
    public void ModuloInASecondFilterUsesThePreviousGuard()
    {
        var query = Rows.Where(x => x.Score.Filter(n => n != 0).Filter(n => 100 % n == 16).IsSome);
        Assert.Matches(@" % CASE\s+WHEN [^\r\n]*<> 0 THEN", query.ToQueryString());
        Assert.Equal(3, query.Single().Id);
    }

    [Fact]
    public void ComputedDivisorsUseTheGuardFromTheQueryExpression()
    {
        var query = Rows.OrderBy(x => x.Id).Select(x =>
            (from n in x.Score
             where n != 42
             let quotient = 84 / (42 - n)
             where quotient > 0
             select quotient).IfNone(-1));

        var sql = query.ToQueryString();
        Assert.Contains(" / CASE", sql);
        Assert.DoesNotMatch(@" / (?!CASE\s+WHEN [^\r\n]*<> 42 THEN 42 - )", sql);
        Assert.Equal(new[] { -1, 2, -1 }, query.ToArray());
    }

    [Fact]
    public void SelectManyAndDecimalDivisionKeepFilteredDivisors()
    {
        var ratios = Rows.OrderBy(x => x.Id).Select(x =>
            (from n in x.Score.Filter(n => n != 0)
             from price in x.Price
             select 100 / n).IfNone(-1));
        Assert.Matches(@" / CASE\s+WHEN [^\r\n]*<> 0 THEN", ratios.ToQueryString());
        Assert.Equal(new[] { -1, -1, 2 }, ratios.ToArray());

        var prices = Rows.OrderBy(x => x.Id).Select(x =>
            x.Price.Filter(p => p != 0m).Map(p => 3m / p).Filter(p => p > 0m).IfNone(-1m));
        Assert.Matches(db.Database.IsSqlite()
            ? @"ef_divide\([^,]+, CASE\s+WHEN [^\r\n]*<> "
            : @" / CASE\s+WHEN [^\r\n]*<> ", prices.ToQueryString());
        Assert.Equal(new[] { -1m, -1m, 2m }, prices.ToArray());
    }

    [Fact]
    public void AlternativeUsesFirstPresentOptionAndPreservesZero()
    {
        Option<int> fallback = 17;
        var q = Rows.OrderBy(x => x.Id).Select(x => x.Score | fallback);
        Assert.Contains("COALESCE", q.ToQueryString());
        Assert.Equal(new Option<int>[] { 17, 0, 42 }, q.ToArray());
        fallback = Option<int>.None;
        Assert.Equal(new Option<int>[] { Option<int>.None, 0, 42 }, q.ToArray());
        Assert.Equal(1, Rows.Single(x => (x.Score | x.Name.Map(s => s.Length)).IsNone).Id);
        Assert.Equal(3, Rows.Count(x => (Option.Some(0) | x.Score).Map(n => n + 1) == 1));
        Assert.Equal(2, Rows.Single(x => ((x.Score | fallback) | Option.Some(10)) == 0).Id);
        Assert.Equal(1, Rows.Single(x => (x.Score | Prelude.Some(x.Id)) == 1).Id);
    }

    [Fact]
    public void ContainsHandlesMissingValuesEmptyListsAndCacheReuse()
    {
        Option<int>[] keys = [Option<int>.None, 0, 0];
        var query = Rows.Where(x => keys.Contains(x.Score)).OrderBy(x => x.Id).Select(x => x.Id);
        Assert.Contains("WHERE", query.ToQueryString());
        Assert.Equal(new[] { 1, 2 }, query.ToArray());
        keys = [42];
        Assert.Equal(new[] { 3 }, query.ToArray());
        keys = [];
        Assert.Empty(query.ToArray());
        keys = [Option<int>.None];
        Assert.Equal(new[] { 1 }, query.ToArray());
        Assert.Equal(2, Rows.Count(x => !keys.Contains(x.Score)));
        var names = new List<Option<string>> { Option<string>.None, "" };
        Assert.Equal(2, Rows.Count(x => names.Contains(x.Name)));
        names.Clear();
        Assert.Empty(Rows.Where(x => names.Contains(x.Name)));
        Assert.Equal(2, Rows.Count(x => new Option<int>[] { Option<int>.None, 1 }
            .Contains(x.Score.Map(n => n + 1))));
    }

    [Fact]
    public void QueryableContainsMatchesNoneAndCorrelatedColumns()
    {
        var keys = Rows.Where(x => x.Id < 3).Select(x => x.Score);
        Assert.True(keys.Contains(Option<int>.None));
        Assert.False(keys.Contains(Option.Some(42)));
        var query = Rows.Where(x => keys.Contains(x.Score)).Select(x => x.Id);
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(new[] { 1, 2 }, query.OrderBy(id => id).ToArray());
    }

    [Fact]
    public void IntermediateSelectKeepsFilteringAndSortingInSql()
    {
        var query = Rows.Select(x => x.Score.Map(n => n + 1))
            .Where(s => s.IsSome).OrderByDescending(s => s);
        var sql = query.ToQueryString();
        Assert.Contains("WHERE", sql);
        Assert.Contains("ORDER BY", sql);
        Assert.Equal(new Option<int>[] { 43, 1 }, query.ToArray());
        Assert.Equal(2, Rows.Select(x => x.Score).Count(s => s.IsSome));
        Assert.True(Rows.Select(x => x.Score).Any(s => s.IsNone));
        Assert.True(Rows.Select(x => x.Score).All(s => s.ForAll(n => n >= 0)));
        Assert.Equal(Option.Some(0), Rows.Select(x => x.Score).Single(s => s == 0));
    }

    [Fact]
    public void IntermediateAnonymousProjectionsComposeWithoutMovingFiltersAcrossPaging()
    {
        var query = Rows.Select(x => new { x.Id, Points = x.Score })
            .OrderBy(x => x.Id % 2).ThenByDescending(x => x.Points)
            .Select(x => new { x.Id, Adjusted = x.Points.Map(i => i + 1) })
            .Where(x => x.Adjusted.IsSome)
            .Select(x => x.Adjusted.IfNone(-1));
        Assert.Contains("WHERE", query.ToQueryString());
        Assert.Equal(new[] { 1, 43 }, query.ToArray());
        var page = Rows.OrderBy(x => x.Id).Select(x => x.Score).Take(2).Where(s => s.IsSome);
        Assert.Equal(new Option<int>[] { 0 }, page.ToArray());
    }

    [Fact]
    public void QuerySyntaxWithThreeSourcesRequiresEveryInputEvenForConstantResults()
    {
        db.AddRange(new Sample(4, 5, null, null, 1m), new Sample(5, 5, "x", null, null),
            new Sample(6, null, "x", null, 1m));
        db.SaveChanges();
        var query = Rows.Where(x => (from a in x.Score
                                     from b in x.Name
                                     from c in x.Price
                                     select 0).IsSome);
        Assert.Equal(new[] { 2, 3 }, query.OrderBy(x => x.Id).Select(x => x.Id).ToArray());
        var totals = Rows.OrderBy(x => x.Id).Select(x =>
            (from a in x.Score from b in x.Name from c in x.Price select a + b.Length + c).IfNone(-1m));
        Assert.Equal(new[] { -1m, 0m, 46.5m, -1m, -1m, -1m }, totals.ToArray());
    }

    [Fact]
    public void LetAndWhereCanReferToEarlierSourcesAndNestedOptions()
    {
        var offset = 1;
        var query = Rows.Where(x =>
            (from score in x.Score
             let adjusted = score + offset
             from name in x.Name
             where adjusted > name.Length
             let result = x.Score.Map(n => n + adjusted)
             select result.IfNone(-1) + name.Length).Exists(n => n > 1));
        Assert.Contains("WHERE", query.ToQueryString());
        Assert.Equal(3, query.Single().Id);
        offset = 2;
        Assert.Equal(2, query.Count());
        var projected = Rows.OrderBy(x => x.Id).Select(x =>
            (from n in x.Score let value = n + 1 where value > 1 select value));
        Assert.Equal(new Option<int>[] { Option<int>.None, Option<int>.None, 43 }, projected.ToArray());
    }

    [Fact]
    public void ScalarChainsShareOneNullGuard()
    {
        var query = Rows.OrderBy(x => x.Id)
            .Select(x => x.Score.Map(n => n + 1).Filter(n => n > 1).Map(n => n * 2).Map(n => n + 1));
        Assert.Equal(new Option<int>[] { Option<int>.None, Option<int>.None, 87 }, query.ToArray());
        Assert.Equal(1, query.ToQueryString().Split("CASE").Length - 1);
        var nested = Rows.Where(x => x.Score.Bind(i =>
            x.Name.Bind(s => x.Score.Map(j => i + j + s.Length))).Exists(n => n > 0));
        Assert.Equal(3, nested.Single().Id);
    }

    [Fact]
    public void RewritingKeepsNullableAndNestedOptionResultsUnsupported()
    {
        Assert.Throws<NotSupportedException>(() => Rows.Where(x => x.Score.Map(n => (int?)n).IsSome).ToQueryString());
        Assert.Throws<NotSupportedException>(() => Rows.Where(x => x.Score.Map(n => Option.Some(n)).IsSome).ToQueryString());
    }

    [Fact]
    public void ReusingAnOptionListAcrossPredicatesReadsTheCurrentKeys()
    {
        Option<int>[] keys = [0, 1];
        var query = Rows.Where(x => keys.Contains(x.Score) && keys.Contains(x.Score.Map(n => n + 1)));
        Assert.Equal(2, query.Single().Id);
        keys = [Option<int>.None];
        Assert.Equal(1, query.Single().Id);
        keys = [];
        Assert.Empty(query.ToArray());
        Assert.Equal(3, Rows.Count(x => !new Option<int>[] { }.Contains(x.Score)));
    }

    [Fact]
    public void DifferentFallbacksInOneQueryReadTheirOwnCurrentValues()
    {
        var first = 10;
        var second = 20;
        var query = Rows.OrderBy(x => x.Id)
            .Select(x => x.Score.IfNone(() => first) + x.Score.Match(i => i, () => second));
        Assert.Equal(new[] { 30, 0, 84 }, query.ToArray());
        first = 2;
        Assert.Equal(new[] { 22, 0, 84 }, query.ToArray());
    }

    [Fact]
    public void NestedExpressionsMatchLanguageExtOnMissingZeroAndNegativeValues()
    {
        db.AddRange(new Sample(4, -1, null, null, 1m), new Sample(5, 2, "Hi", null, null),
            new Sample(6, null, "X", null, 1m));
        db.SaveChanges();
        // PostgreSQL rounds numeric casts. SQLite cannot translate decimal Truncate.
        var truncate = db.Database.IsNpgsql();
        System.Linq.Expressions.Expression<Func<Sample, Option<int>>> score = x =>
            (from n in x.Score
             from name in x.Name
             where n >= 0
             let adjusted = n + name.Length
             from price in x.Price
             select adjusted + (int)(truncate ? Math.Truncate(price) : price)) | x.Name.Map(s => s.Length);
        var ordered = Rows.OrderBy(x => x.Id);
        var expected = ordered.ToList().Select(score.Compile()).ToArray();
        var actual = ordered.Select(score);
        Assert.Contains("COALESCE", actual.ToQueryString());
        Assert.Equal(expected, actual.ToArray());
        Assert.Equal(expected.Where(s => s.IsSome).Select(s => s.ToNullable()),
            actual.Where(s => s.IsSome).Select(s => s.ToNullable()).ToArray());
    }

    [Fact]
    public void IntermediateProjectionSupportsNestedAnonymousMembersAndScalarOperations()
    {
        var values = Rows.Select(x => new { Stats = new { x.Score }, x.Id })
            .Where(row => row.Stats.Score.IsSome)
            .OrderBy(row => row.Stats.Score)
            .Select(row => row.Stats.Score.Map(n => n + row.Id));
        Assert.Equal(new Option<int>[] { 2, 45 }, values.ToArray());
        Assert.Equal(2, values.First().IfNone(-1));
        Assert.Equal(45, values.Last(s => s.IsSome).IfNone(-1));
        Assert.Equal(2, values.Min(s => s.ToNullable()));
        Assert.Equal(23.5, values.Average(s => s.ToNullable()));
        Assert.Equal(47, values.Sum(s => s.IfNone(0)));
    }

    private sealed class Request
    {
        public int Default { get; set; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowFallbackReadsTheCurrentRequestInPredicatesAndOrdering(bool match)
    {
        var request = new Request { Default = 9 };
        var filtered = match
            ? Rows.Where(x => x.Score.Match(n => n, () => request.Default + x.Id) > 7)
            : Rows.Where(x => x.Score.IfNone(() => request.Default + x.Id) > 7);
        var ordered = match
            ? Rows.OrderByDescending(x => x.Score.Match(n => n, () => request.Default - x.Id))
            : Rows.OrderByDescending(x => x.Score.IfNone(() => request.Default - x.Id));

        Assert.Equal(new[] { 1, 3 }, await filtered.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync());
        Assert.Equal(new[] { 3, 1, 2 }, ordered.Select(x => x.Id).ToArray());
        request.Default = 0;
        Assert.Equal(3, (await filtered.SingleAsync()).Id);
        Assert.Equal(new[] { 3, 2, 1 }, ordered.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void RowFallbackAllowsPropertiesAndMethodsInSqlPredicates()
    {
        var text = "hello";
        Assert.Equal(1, Rows.Single(x => x.Score.IfNone(() => text.Length + x.Id) == 6).Id);
        Assert.Equal(1, Rows.Single(x => x.Score.IfNone(() => Math.Abs(-5) + x.Id) == 6).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectFactoryRunsOnlyForMissingValuesInTheFinalProjection(bool match)
    {
        db.Add(new Sample(4, null, null, null, null));
        db.SaveChanges();
        var factory = new Factory();
        Func<int> next = factory.Next;
        var rows = Rows.OrderBy(x => x.Id);
        var query = match
            ? rows.Select(x => x.Score.Match(n => n, next))
            : rows.Select(x => x.Score.IfNone(next));

        _ = query.ToQueryString();
        Assert.Equal(0, factory.Calls);
        Assert.Equal(new[] { 101, 0, 42, 102 }, query.ToArray());
        Assert.Equal(2, factory.Calls);
    }

    [Fact]
    public void CachedMixedFallbackUsesTheCurrentCallback()
    {
        int[] Read(Factory factory) => Rows.OrderBy(x => x.Id)
            .Select(x => x.Score.IfNone(() => x.Id + factory.Next())).ToArray();

        var first = new Factory();
        var second = new Factory();
        Assert.Equal(new[] { 102, 0, 42 }, Read(first));
        Assert.Equal(new[] { 102, 0, 42 }, Read(second));
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public void CompiledMixedFallbackInvokesTheSuppliedDelegatePerMissingRow()
    {
        db.Add(new Sample(4, null, null, null, null));
        db.SaveChanges();
        var query = EF.CompileQuery((OptionsContext context, Func<int> next) =>
            context.Set<Sample>().OrderBy(x => x.Id)
                .Select(x => x.Score.IfNone(() => next() + x.Id)));
        var factory = new Factory();
        Assert.Equal(new[] { 102, 0, 42, 106 }, query(db, factory.Next).ToArray());
        Assert.Equal(2, factory.Calls);
    }

    [Fact]
    public void DerivedQueriesUseTheBaseMappingForPredicatesAndOrdering()
    {
        db.AddRange(new Ranked(1, 9), new Player(2, null), new Player(3, 0), new Captain(4, 42));
        db.SaveChanges();

        Assert.Equal(2, db.Set<Player>().Single(x => x.Rank.IsNone).Id);
        Assert.Equal(3, db.Set<Ranked>().OfType<Player>().Single(x => x.Rank == 0).Id);
        var ranks = db.Set<Player>().OrderBy(x => x.Rank).Select(x => x.Rank.IfNone(-1));
        Assert.Contains("COALESCE", ranks.ToQueryString());
        Assert.Equal(new[] { -1, 0, 42 }, ranks.ToArray());
        Assert.Equal(4, db.Set<Captain>().Single(x => x.Rank.Exists(n => n > 0)).Id);
    }

    [Fact]
    public void InheritedOptionsComposeThroughIntermediateProjections()
    {
        db.AddRange(new Player(1, null), new Player(2, 0), new Player(3, 42));
        db.SaveChanges();

        var projected = db.Set<Player>().Select(x => x.Rank);
        Assert.Equal(new[] { 0, 42 }, projected.Where(r => r.IsSome)
            .OrderBy(r => r).Select(r => r.IfNone(-1)).ToArray());
        var anonymous = db.Set<Player>().Select(x => new { x.Id, x.Rank });
        Assert.Equal(1, anonymous.Single(x => x.Rank.IsNone).Id);
    }

    [Fact]
    public void HiddenOptionDoesNotReuseTheBaseField()
    {
        db.Add(new HiddenRank(1, 42));
        db.SaveChanges();

        Assert.Equal(1, db.Set<Ranked>().Single(x => x.Rank == 42).Id);
        Assert.Throws<InvalidOperationException>(() =>
            db.Set<HiddenRank>().Where(x => x.Rank.IsSome).ToQueryString());
        Assert.Throws<InvalidOperationException>(() =>
            db.Set<HiddenRank>().Where(x => x.Rank.ToNullable() == 42).ToQueryString());
        Assert.True(db.Set<HiddenRank>().Select(x => x.Rank).Single().IsNone);
    }

    [Fact]
    public void IfNoneActionRunsOnTheClientOncePerMissingRow()
    {
        var calls = 0;
        Action missing = () => calls++;
        var query = Rows.Select(x => x.Score.IfNone(missing));
        _ = query.ToQueryString();
        Assert.Equal(0, calls);
        Assert.Equal(new Unit[3], query.ToArray());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void MatchAcceptsScalarSubtypesOfItsResult()
    {
        var rows = Rows.OrderBy(x => x.Id);
        Assert.Equal(new object[] { "missing", 0, 42 },
            rows.Select(x => x.Score.Match<object>(n => n, "missing")).ToArray());
        Assert.Equal(new object[] { "missing", "", "ABC" },
            rows.Select(x => x.Name.Match<object>(n => n, "missing")).ToArray());
        Assert.Equal(new IComparable[] { "missing", 0, 42 },
            rows.Select(x => x.Score.Match<IComparable>(n => n, "missing")).ToArray());
    }

    private void AssertGuarded(IQueryable query)
    {
        var sql = query.ToQueryString();
        Assert.Matches(db.Database.IsSqlite()
            ? @"ef_(divide|mod)\([^,]+, CASE" : @"[/%] CASE", sql);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchGuardsComputedDivisorsEvenWithClientFallback(bool modulo)
    {
        Func<decimal> missing = () => -1m;
        var rows = Rows.OrderBy(x => x.Id);
        var q = modulo
            ? rows.Select(x => x.Score.Filter(_ => x.Id != 2).Match(_ => 100m % (x.Id - 2), missing))
            : rows.Select(x => x.Score.Filter(_ => x.Id != 2).Match(_ => 100m / (x.Id - 2), missing));
        AssertGuarded(q);
        Assert.Equal(new[] { -1m, -1m, modulo ? 0m : 100m }, q.ToArray());
    }

    private static bool IsPositive(decimal value) => value > 0m;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuantifiersGuardDivisorsInSqlAndClientProjections(bool all)
    {
        var rows = Rows.OrderBy(x => x.Id);
        var ids = (all
            ? rows.Where(x => x.Score.Filter(_ => x.Id != 2).ForAll(_ => 100m / (x.Id - 2) > 0m))
            : rows.Where(x => x.Score.Filter(_ => x.Id != 2).Exists(_ => 100m / (x.Id - 2) > 0m)))
            .Select(x => x.Id);
        AssertGuarded(ids);
        Assert.Equal(all ? new[] { 1, 2, 3 } : new[] { 3 }, ids.ToArray());

        var flags = all
            ? rows.Select(x => x.Score.Filter(_ => x.Id != 2).ForAll(_ => IsPositive(100m / (x.Id - 2))))
            : rows.Select(x => x.Score.Filter(_ => x.Id != 2).Exists(_ => IsPositive(100m / (x.Id - 2))));
        AssertGuarded(flags);
        Assert.Equal(new[] { all, all, true }, flags.ToArray());
    }

    private sealed class OptionsContext : Microsoft.EntityFrameworkCore.DbContext
    {
        public List<string> Commands { get; } = new();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            var connection = Environment.GetEnvironmentVariable("OPTION_TEST_CONNECTION");
            switch (Environment.GetEnvironmentVariable("OPTION_TEST_PROVIDER"))
            {
                case null: options.UseSqlite("Data Source=:memory:"); break;
                case "PostgreSQL": options.UseNpgsql(connection); break;
                case "SqlServer": options.UseSqlServer(connection); break;
                default: throw new InvalidOperationException("Unknown OPTION_TEST_PROVIDER");
            }
            options.LogTo((id, _) => id == RelationalEventId.CommandExecuted,
                e => Commands.Add(((CommandExecutedEventData)e).Command.CommandText));
            options.AddOptionalTranslator();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var tpt = modelBuilder.Entity<Named<TptEntry>>();
            tpt.UseTptMappingStrategy().ToTable("NamedBase");
            tpt.Property(x => x.Id).ValueGeneratedNever();
            tpt.HasOptionProperty(x => x.Label);
            modelBuilder.Entity<TptEntry>();

            var tpc = modelBuilder.Entity<Named<TpcEntry>>();
            tpc.UseTpcMappingStrategy();
            tpc.Property(x => x.Id).ValueGeneratedNever();
            tpc.HasOptionProperty(x => x.Label);
            modelBuilder.Entity<TpcEntry>();

            var ranked = modelBuilder.Entity<Ranked>();
            ranked.Property(x => x.Id).ValueGeneratedNever();
            ranked.HasOptionProperty(x => x.Rank, "_rank");
            modelBuilder.Entity<Player>();
            modelBuilder.Entity<Captain>();
            modelBuilder.Entity<HiddenRank>();

            var entity = modelBuilder.Entity<Sample>();
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.HasOptionProperty(x => x.Score, "_score");
            entity.HasOptionProperty(x => x.Token);
            entity.HasOptionProperty(x => x.Price);
            entity.HasOptionProperty(x => x.Name);
            entity.HasOptionProperty(x => x.State).HasConversion<string>();
        }
    }

    private class Ranked
    {
        private int? _rank;
        public int Id { get; set; }
        public Option<int> Rank => Prelude.Optional(_rank);

        protected Ranked() { }
        public Ranked(int id, int? value) => (Id, _rank) = (id, value);
    }

    private class Player : Ranked
    {
        protected Player() { }
        public Player(int id, int? value) : base(id, value) { }
    }

    private sealed class Captain : Player
    {
        private Captain() { }
        public Captain(int id, int? value) : base(id, value) { }
    }

    private sealed class HiddenRank : Ranked
    {
        private HiddenRank() { }
        public HiddenRank(int id, int? value) : base(id, value) { }
        public new Option<int> Rank => Option<int>.None;
    }

    private sealed class Sample
    {
        private int? _score;
        private string? name;
        private Guid? token;
        private decimal? price;
        private Status? state = null;

        public int Id { get; set; }
        public Option<int> Score => Prelude.Optional(_score);
        public Option<string> Name => Prelude.Optional(name);
        public Option<Guid> Token => Prelude.Optional(token);
        public Option<decimal> Price => Prelude.Optional(price);
        public Option<Status> State => Prelude.Optional(state);

        private Sample() { }

        public Sample(int id, int? score, string? name, Guid? token, decimal? price)
            => (Id, _score, this.name, this.token, this.price) = (id, score, name, token, price);
    }
}
