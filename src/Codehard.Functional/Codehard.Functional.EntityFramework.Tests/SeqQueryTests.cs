using LanguageExt;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class SeqQueryTests : IDisposable
{
    private readonly Store db = new();
    private IQueryable<Order> Orders => db.Set<Order>();

    public SeqQueryTests()
    {
        if (db.Database.IsSqlite()) db.Database.OpenConnection();
        db.Database.EnsureCreated();
        // Each test rolls back its own data when the context is disposed.
        db.Database.BeginTransaction();
        db.AddRange(
            new Order(1),
            new Order(2).Add(5, null),
            new Order(3).Add(5, 0).Add(15, 15),
            new Order(4).Add(20, null).Add(20, 5));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task ExistsUsesCorrelatedSqlAndDoesNotLoadChildren()
    {
        var query = Orders.Where(o => o.Lines.Exists(l => l.Quantity > 10)).OrderBy(o => o.Id);
        Assert.Contains("EXISTS", query.ToQueryString());
        var matches = await query.ToListAsync();
        Assert.Equal(new[] { 3, 4 }, matches.Select(o => o.Id));
        Assert.Empty(db.ChangeTracker.Entries<Line>());
        Assert.All(matches, o => Assert.False(db.Entry(o).Collection(Order.Navigation).IsLoaded));
    }

    [Fact]
    public async Task IncludeSeqLoadsAllLinesOfMatchingOrders()
    {
        var result = await Orders.AsNoTracking()
            .Where(o => o.Lines.Exists(l => l.Quantity == 15))
            .IncludeSeq(o => o.Lines)
            .SingleAsync();

        Assert.Equal(3, result.Id);
        Assert.Equal(new[] { 5, 15 }, result.Lines.AsEnumerable().Select(l => l.Quantity).OrderBy(x => x));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void CapturedThresholdIsBoundOnEachExecution()
    {
        var limit = 10;
        var query = Orders.Where(o => o.Lines.Exists(l => l.Quantity > limit))
            .OrderBy(o => o.Id).Select(o => o.Id);
        Assert.Contains("@", query.ToQueryString());
        Assert.Equal(new[] { 3, 4 }, query.ToArray());
        limit = 15;
        Assert.Equal(4, query.Single());
        limit = 20;
        Assert.Empty(query.ToArray());
    }

    [Fact]
    public void ForAllIsTrueForEmptyCollectionsAndRejectsMixedOnes()
    {
        var query = Orders.Where(o => o.Lines.ForAll(l => l.Quantity > 10));
        Assert.Contains("NOT EXISTS", query.ToQueryString());
        Assert.Equal(new[] { 1, 4 }, query.OrderBy(o => o.Id).Select(o => o.Id).ToArray());
    }

    [Fact]
    public void ScalarProjectionExecutesWithoutMaterializingTheGraph()
    {
        var query = Orders.OrderBy(o => o.Id).Select(o => new
        {
            o.Lines.Count,
            o.Lines.Length,
            o.Lines.IsEmpty,
            Any = o.Lines.Any(),
            Large = o.Lines.Exists(l => l.Quantity > 10)
        });
        var sql = query.ToQueryString();
        Assert.Contains("COUNT(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXISTS", sql);
        var rows = query.ToArray();
        Assert.Equal(new[] { 0, 1, 2, 2 }, rows.Select(r => r.Count));
        Assert.All(rows, r => Assert.Equal(r.Count, r.Length));
        Assert.Equal(new[] { true, false, false, false }, rows.Select(r => r.IsEmpty));
        Assert.All(rows, r => Assert.Equal(!r.IsEmpty, r.Any));
        Assert.Equal(new[] { false, false, true, true }, rows.Select(r => r.Large));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void FilteredCountsAndOrderingIncludeZeroMatches()
    {
        var query = Orders.OrderByDescending(o => o.Lines.Filter(l => l.Quantity > 10).Count)
            .ThenBy(o => o.Id)
            .Select(o => new { o.Id, Count = o.Lines.Where(l => l.Quantity > 10).Length });
        Assert.Contains("COUNT(", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        var rows = query.ToArray();
        Assert.Equal(new[] { 4, 3, 1, 2 }, rows.Select(r => r.Id));
        Assert.Equal(new[] { 2, 1, 0, 0 }, rows.Select(r => r.Count));
    }

    [Fact]
    public void FiltersComposeWithQuantifiersAndOuterReferences()
    {
        var query = Orders.Where(o => o.Lines.Filter(l => l.Quantity > 10)
            .Exists(l => l.Quantity == o.Id * 5 && l.Quantity < 20));
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(3, query.Single().Id);
        Assert.Equal(3, Orders.Count(o => o.Lines.Filter(l => l.Quantity > 10).ForAll(l => l.Quantity > 15)));
    }

    [Fact]
    public void LinqPredicateOverloadsUseTheSameMapping()
    {
        var query = Orders.Where(o => o.Lines.Any(l => l.Quantity == 5)
            && o.Lines.All(l => l.Quantity < 10));
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(2, query.Single().Id);
        Assert.Equal(4, Orders.Single(o => o.Lines.Count(l => l.Quantity > 10) == 2).Id);
    }

    [Fact]
    public void OptionPredicateInsideExistsUsesBothTranslators()
    {
        var query = Orders.Where(o => o.Lines.Exists(l => l.Discount.IsSome && l.Discount == 0));
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Contains("IS NOT NULL", query.ToQueryString());
        Assert.Equal(3, query.Single().Id);
    }

    [Fact]
    public void UnmappedSequenceDoesNotBorrowAMappingByChildType()
    {
        var query = Orders.Where(o => o.Unmapped.Exists(l => l.Quantity > 0));
        Assert.Throws<InvalidOperationException>(() => query.ToQueryString());
    }

    [Fact]
    public void LocalSequenceKeepsItsOwnValues()
    {
        var local = Seq<int>.Empty.Add(3);
        Assert.Equal(3, Orders.Single(o => o.Id == local.Count + 2).Id);
    }

    [Fact]
    public void EmptyAndNegatedExistsIncludeOrdersWithoutLines()
    {
        var query = Orders.Where(o => !o.Lines.Exists(l => l.Quantity >= 15));
        Assert.Contains("NOT EXISTS", query.ToQueryString());
        Assert.Equal(new[] { 1, 2 }, query.OrderBy(o => o.Id).Select(o => o.Id).ToArray());
        Assert.Equal(1, Orders.Single(o => o.Lines.IsEmpty).Id);
        Assert.Equal(3, Orders.Count(o => o.Lines.Any()));
    }

    [Fact]
    public async Task CompiledPredicateCanUseDifferentThresholds()
    {
        var count = EF.CompileAsyncQuery((Store context, int limit) =>
            context.Set<Order>().Count(o => o.Lines.Exists(l => l.Quantity > limit)));

        Assert.Equal(2, await count(db, 10));
        Assert.Equal(1, await count(db, 15));
    }

    [Fact]
    public void UnsupportedProjectionCannotCountAnUnloadedSequenceInMemory()
    {
        var query = Orders.Select(o => o.Lines.Take(1).Count);
        var error = Assert.Throws<NotSupportedException>(() => query.ToQueryString());
        Assert.Contains("IncludeSeq", error.Message);
    }

    [Fact]
    public void CapturedDelegateCannotBeEvaluatedAsASqlPredicate()
    {
        Func<Line, bool> predicate = line => line.Quantity > 10;
        var query = Orders.Where(o => o.Lines.Exists(predicate));
        Assert.Throws<NotSupportedException>(() => query.ToQueryString());
    }

    [Fact]
    public void UnmappedBaseClassCastUsesConcreteNavigation()
    {
        var query = Orders.OrderBy(o => o.Id).Select(o => ((OrderBase)o).Lines.Count);
        Assert.Equal(new[] { 0, 1, 2, 2 }, query.ToArray());
        Assert.Contains("COUNT(", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void GenericInterfaceProjectionCountsInSql()
    {
        static IQueryable<int> Counts<T>(IQueryable<T> orders) where T : class, IHasLines =>
            orders.Select(o => o.Lines.Count);

        var query = Counts(Orders.OrderBy(o => o.Id));
        Assert.Equal(new[] { 0, 1, 2, 2 }, query.ToArray());
        Assert.Contains("COUNT(", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void GenericInterfacePredicateUsesExists()
    {
        static IQueryable<T> LargeOrders<T>(IQueryable<T> orders) where T : class, IHasLines =>
            orders.Where(o => o.Lines.Exists(l => l.Quantity > 10));

        var query = LargeOrders(Orders).OrderBy(o => o.Id).Select(o => o.Id);
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(new[] { 3, 4 }, query.ToArray());
    }

    [Fact]
    public void UnsupportedMapAfterIncludeExplainsWhenToMaterialize()
    {
        var query = Orders.IncludeSeq(o => o.Lines).Select(o => o.Lines.Map(l => l.Quantity));
        var error = Assert.Throws<NotSupportedException>(() => query.ToQueryString());
        Assert.Contains("ToListAsync()", error.Message);
    }

    private interface IHasLines
    {
        Seq<Line> Lines { get; }
    }

    private abstract class OrderBase : IHasLines
    {
        protected Seq<Line> lines = Seq<Line>.Empty;
        public Seq<Line> Lines => lines;
    }

    private sealed class Order : OrderBase
    {
        public const string Navigation = nameof(LineItems);
        public int Id { get; private set; }
        public Seq<Line> Unmapped => Seq<Line>.Empty;
        private ICollection<Line> LineItems => new SeqNavigation<Line>(() => lines, xs => lines = xs);
        public Order(int id) => Id = id;

        public Order Add(int quantity, int? discount)
        {
            lines = lines.Add(new Line(quantity, discount));
            return this;
        }
    }

    private sealed class Line
    {
        private int? discount;
        public int Id { get; private set; }
        public int OrderId { get; private set; }
        public int Quantity { get; private set; }
        public Option<int> Discount => Prelude.Optional(discount);
        public Line(int quantity, int? discount) => (Quantity, this.discount) = (quantity, discount);
    }

    private sealed class Store : Microsoft.EntityFrameworkCore.DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            var connection = Environment.GetEnvironmentVariable("SEQ_TEST_CONNECTION");
            switch (Environment.GetEnvironmentVariable("SEQ_TEST_PROVIDER"))
            {
                case null: options.UseSqlite("Data Source=:memory:"); break;
                case "PostgreSQL": options.UseNpgsql(connection); break;
                case "SqlServer": options.UseSqlServer(connection); break;
                default: throw new InvalidOperationException("Unknown SEQ_TEST_PROVIDER");
            }
            options.AddOptionalTranslator().AddSeqTranslator();
        }

        protected override void OnModelCreating(ModelBuilder model)
        {
            var orders = model.Entity<Order>();
            orders.Property(o => o.Id).ValueGeneratedNever();
            orders.Ignore(o => o.Unmapped);
            orders.HasManySeq(o => o.Lines, Order.Navigation).WithOne().HasForeignKey(l => l.OrderId);
            model.Entity<Line>().HasOptionProperty(l => l.Discount);
        }
    }
}
