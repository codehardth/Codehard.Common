using LanguageExt;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Codehard.Functional.EntityFramework.Tests;

public class OptionQueryTests : IDisposable
{
    private readonly OptionsContext db = new();
    private IQueryable<Sample> Rows => db.Set<Sample>();

    public OptionQueryTests()
    {
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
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
        Assert.Equal(new[] { Option<int>.Some(42), Option<int>.Some(0), Option<int>.None }, query.ToArray());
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
        Assert.Contains("length(", query.ToQueryString().ToLowerInvariant());
        Assert.Equal(new[] { Option<int>.None, Option<int>.Some(1), Option<int>.Some(4) }, query.ToArray());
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
        Assert.Equal(new[] { Option<int>.None, Option<int>.None, Option<int>.Some(43) }, query.ToArray());
        Assert.Equal(2, Rows.Count(x => x.Score.Bind(n => Option<int>.Some(0)) == 0));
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

    private sealed class OptionsContext : Microsoft.EntityFrameworkCore.DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options)
            => options.UseSqlite("Data Source=:memory:").AddOptionalTranslator();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<Sample>();
            entity.HasOptionProperty(x => x.Score, "_score");
            entity.HasOptionProperty(x => x.Token);
            entity.HasOptionProperty(x => x.Price);
            entity.HasOptionProperty(x => x.Name);
        }
    }

    private sealed class Sample
    {
        private int? _score;
        private string? name;
        private Guid? token;
        private decimal? price;

        public int Id { get; set; }
        public Option<int> Score => Prelude.Optional(_score);
        public Option<string> Name => Prelude.Optional(name);
        public Option<Guid> Token => Prelude.Optional(token);
        public Option<decimal> Price => Prelude.Optional(price);

        private Sample() { }

        public Sample(int id, int? score, string? name, Guid? token, decimal? price)
            => (Id, _score, this.name, this.token, this.price) = (id, score, name, token, price);
    }
}
