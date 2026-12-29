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
