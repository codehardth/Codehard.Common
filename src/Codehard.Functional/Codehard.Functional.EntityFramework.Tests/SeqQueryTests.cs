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
            new Order(3).Add(5, 0, 0.10m).Add(15, 15, 0.25m),
            new Order(4).Add(20, null).Add(20, 5, 1.75m));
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

    [Fact]
    public async Task AggregateProjectionUsesSqlWithoutLoadingLines()
    {
        var query = Orders.OrderBy(o => o.Id).Select(o => new
        {
            Sum = o.Lines.Sum(l => l.Quantity),
            Average = o.Lines.Average(l => (int?)l.Quantity),
            Min = o.Lines.Min(l => (int?)l.Quantity),
            Max = o.Lines.Max(l => (int?)l.Quantity)
        });
        var sql = query.ToQueryString();
        foreach (var function in new[] { "SUM(", "AVG(", "MIN(", "MAX(" })
            Assert.Contains(function, sql, StringComparison.OrdinalIgnoreCase);

        var rows = await query.ToListAsync();
        Assert.Equal(new[] { 0, 5, 20, 40 }, rows.Select(r => r.Sum));
        Assert.Equal(new double?[] { null, 5, 10, 20 }, rows.Select(r => r.Average));
        Assert.Equal(new int?[] { null, 5, 5, 20 }, rows.Select(r => r.Min));
        Assert.Equal(new int?[] { null, 5, 15, 20 }, rows.Select(r => r.Max));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void DecimalAggregatesHandleEmptyAllNullAndMixedRows()
    {
        var query = Orders.OrderBy(o => o.Id).Select(o => new
        {
            Sum = o.Lines.Sum(l => l.Amount),
            Average = o.Lines.Average(l => l.Amount),
            Min = o.Lines.Min(l => l.Amount),
            Max = o.Lines.Max(l => l.Amount)
        });
        var sql = query.ToQueryString();
        foreach (var function in new[] { "SUM(", "AVG(", "MIN(", "MAX(" })
            Assert.Contains(function, sql, StringComparison.OrdinalIgnoreCase);

        var rows = query.ToArray();
        Assert.Equal(new decimal?[] { 0, 0, 0.35m, 1.75m }, rows.Select(r => r.Sum));
        Assert.Equal(new decimal?[] { null, null, 0.175m, 1.75m }, rows.Select(r => r.Average));
        Assert.Equal(new decimal?[] { null, null, 0.10m, 1.75m }, rows.Select(r => r.Min));
        Assert.Equal(new decimal?[] { null, null, 0.25m, 1.75m }, rows.Select(r => r.Max));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void FilteredSumAndAverageComposeWithWhereAndOrdering()
    {
        var minimum = 10;
        var query = Orders.Where(o => o.Lines.Filter(l => l.Quantity > minimum).Sum(l => l.Quantity) > 0)
            .OrderByDescending(o => Enumerable.Average(o.Lines, l => l.Quantity))
            .Select(o => o.Id);
        Assert.Equal(new[] { 4, 3 }, query.ToArray());
        minimum = 15;
        Assert.Equal(4, query.Single());
    }

    [Fact]
    public void NonNullableAggregatesKeepTheSelectedNumericOverload()
    {
        var row = Orders.Where(o => o.Id == 3).Select(o => new
        {
            Average = Enumerable.Average(o.Lines, l => l.Quantity + (l.Quantity > 10 ? 1 : 0)),
            Sum = o.Lines.Sum(l => (long)l.Quantity),
            Min = o.Lines.Min(l => l.Quantity),
            Max = o.Lines.Max(l => l.Quantity)
        }).Single();
        Assert.Equal(10.5, row.Average);
        Assert.Equal(20L, row.Sum);
        Assert.Equal(5, row.Min);
        Assert.Equal(15, row.Max);
    }

    [Fact]
    public void EntityContainsUsesTheKeyOfTheCurrentDetachedLine()
    {
        var line = db.Set<Line>().AsNoTracking().Single(l => l.Quantity == 15);
        var query = Orders.Where(o => Enumerable.Contains(o.Lines, line)).Select(o => o.Id);
        Assert.Contains("WHERE", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, query.Single());
        line = db.Set<Line>().AsNoTracking().Single(l => l.OrderId == 2);
        Assert.Equal(2, query.Single());
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void FilteredContainsChecksOnlyMatchingRows()
    {
        var line = db.Set<Line>().AsNoTracking().Single(l => l.Quantity == 15);
        var query = Orders.OrderBy(o => o.Id).Select(o => new
        {
            Included = Enumerable.Contains(o.Lines.Where(l => l.Quantity > 10), line),
            Excluded = Enumerable.Contains(o.Lines.Filter(l => l.Quantity < 10), line)
        });
        var rows = query.ToArray();
        Assert.Equal(new[] { false, false, true, false }, rows.Select(r => r.Included));
        Assert.All(rows, row => Assert.False(row.Excluded));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void AggregateWithCapturedDelegateIsRejected()
    {
        Func<Line, int> selector = l => l.Quantity;
        Assert.Throws<NotSupportedException>(() => Orders.Select(o => o.Lines.Sum(selector)).ToQueryString());
    }

    [Fact]
    public void CustomContainsComparerIsRejected()
    {
        var line = new Line(5, null, null);
        var query = Orders.Select(o => Enumerable.Contains(o.Lines, line, EqualityComparer<Line>.Default));
        Assert.Throws<NotSupportedException>(() => query.ToQueryString());
    }

    [Fact]
    public void NonNullableAggregatesOnEmptyRowsDoNotSilentlyReturnZero()
    {
        var empty = Orders.Where(o => o.Id == 1);
        Assert.Throws<InvalidOperationException>(() =>
            empty.Select(o => Enumerable.Average(o.Lines, l => l.Quantity)).Single());
        Assert.Throws<InvalidOperationException>(() => empty.Select(o => o.Lines.Min(l => l.Quantity)).Single());
        Assert.Throws<InvalidOperationException>(() => empty.Select(o => o.Lines.Max(l => l.Quantity)).Single());
    }

    [Fact]
    public void GenericAggregateUsesTheMappedInterfaceAndOptionFilter()
    {
        static IQueryable<int> Totals<T>(IQueryable<T> orders) where T : class, IHasLines =>
            orders.Select(o => o.Lines.Filter(l => l.Discount.IsSome).Sum(l => l.Quantity));

        var query = Totals(Orders.OrderBy(o => o.Id));
        Assert.Contains("SUM(", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { 0, 0, 20, 20 }, query.ToArray());
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void UntranslatableAggregateSelectorDoesNotRunOnTheClient()
    {
        var query = Orders.Select(o => o.Lines.Sum(l => ClientOnly(l.Quantity)));
        Assert.Throws<InvalidOperationException>(() => query.ToQueryString());
    }

    private static int ClientOnly(int quantity) => quantity + 1;

    [Fact]
    public async Task CompiledFilteredSumRebindsTheThreshold()
    {
        var query = EF.CompileAsyncQuery((Store context, int minimum) =>
            context.Set<Order>().Where(o => o.Id == 3)
                .Select(o => o.Lines.Filter(l => l.Quantity > minimum).Sum(l => l.Quantity))
                .Single());
        Assert.Equal(20, await query(db, 0));
        Assert.Equal(15, await query(db, 10));
        Assert.Equal(0, await query(db, 20));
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

        public Order Add(int quantity, int? discount, decimal? amount = null)
        {
            lines = lines.Add(new Line(quantity, discount, amount));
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
        public decimal? Amount { get; private set; }
        public Line(int quantity, int? discount, decimal? amount) =>
            (Quantity, this.discount, Amount) = (quantity, discount, amount);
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
            model.Entity<Line>().Property(l => l.Amount).HasPrecision(12, 4);
            model.Entity<Line>().HasOptionProperty(l => l.Discount);
        }
    }
}
