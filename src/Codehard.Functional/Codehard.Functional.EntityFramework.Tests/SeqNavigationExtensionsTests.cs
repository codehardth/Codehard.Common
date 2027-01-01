using Codehard.Functional.EntityFramework.Monads;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class SeqNavigationExtensionsTests
{
    [Fact]
    public async Task ConventionMapsOnlyTheAdapterAndSupportsReplacement()
    {
        using var db = new Store();
        await db.Seed();
        var entity = db.Model.FindEntityType(typeof(Order))!;
        Assert.Null(entity.FindProperty(nameof(Order.Lines)));
        Assert.Null(entity.FindNavigation(nameof(Order.Lines)));
        Assert.Equal("LinesNavigation", Assert.Single(entity.GetNavigations()).Name);

        var order = await db.Orders.IncludeSeq(o => o.Lines).SingleAsync();
        var items = db.Entry(order).Collection<Line>("LinesNavigation");
        Assert.True(items.IsLoaded);
        var original = Assert.Single(order.Lines);
        Assert.Equal(order.Id, original.OrderId);

        items.ReplaceChildren(order.Lines.Add(new Line("B")));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var saved = await db.Orders.AsNoTracking().IncludeSeq(o => o.Lines).SingleAsync();
        Assert.Equal(new[] { "A", "B" }, saved.Lines.AsEnumerable().Select(l => l.Sku).OrderBy(x => x));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task ExplicitAdapterSupportsComposedQueriesAndThenInclude()
    {
        using var db = new CustomStore();
        await db.Seed();
        var query = db.Orders.AsNoTracking()
            .Where(o => o.Id > 0)
            .OrderBy(o => o.Id)
            .IncludeSeq(o => o.Lines)
            .ThenInclude(l => l.Product);

        Assert.Contains("JOIN", query.ToQueryString());
        Assert.Empty(db.ChangeTracker.Entries());
        var loaded = await query.SingleAsync();
        Assert.Equal("widget", Assert.Single(loaded.Lines).Product!.Name);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task DbQueryWithComposesIncludeSeqAndThenInclude()
    {
        await using var db = new CustomStore();
        await db.Seed();

        var workflow = Db<CustomStore>.Query<Order>()
            .With(q => q.AsNoTracking().IncludeSeq(o => o.Lines).ThenInclude(line => line.Product))
            .ToListDb();

        var order = Assert.Single(await workflow.Run(db).RunAsync());
        Assert.Equal("widget", Assert.Single(order.Lines).Product!.Name);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task SameSelectorUsesTheMappingOfEachContextModel()
    {
        using var conventional = new Store();
        using var custom = new CustomStore();
        await conventional.Seed();
        await custom.Seed();

        foreach (var db in new Store[] { conventional, custom })
        {
            var loaded = await db.Orders.IncludeSeq(o => o.Lines).AsSplitQuery().SingleAsync();
            var mapped = db == conventional ? "LinesNavigation" : Order.CustomName;
            Assert.True(db.Entry(loaded).Collection(mapped).IsLoaded);
            Assert.Equal("A", Assert.Single(loaded.Lines).Sku);
        }
    }

    [Fact]
    public async Task TwoSequencesOfTheSameTypeCanBeLoadedIndependentlyOrTogether()
    {
        using var db = new DualStore();
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Add(new Order().AddLine(new Line("A")).AddOther(new Line("B")));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var onlyOther = await db.Orders.AsNoTracking().IncludeSeq(o => o.Other).SingleAsync();
        Assert.True(onlyOther.Lines.IsEmpty);
        Assert.Equal("B", Assert.Single(onlyOther.Other).Sku);

        var both = await db.Orders.IncludeSeq(o => o.Other).IncludeSeq(o => o.Lines)
            .AsSplitQuery().SingleAsync();
        Assert.Equal("A", Assert.Single(both.Lines).Sku);
        Assert.Equal("B", Assert.Single(both.Other).Sku);
    }

    [Fact]
    public async Task EmptySequenceIsMarkedLoaded()
    {
        using var db = new Store();
        await db.Seed();
        db.Add(new Order());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var orders = await db.Orders.OrderBy(o => o.Id).IncludeSeq(o => o.Lines).ToListAsync();
        Assert.Equal(2, orders.Count);
        Assert.Single(orders[0].Lines);
        Assert.True(orders[1].Lines.IsEmpty);
        Assert.True(db.Entry(orders[1]).Collection("LinesNavigation").IsLoaded);
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData("Id")]
    [InlineData("Lines")]
    [InlineData(" ")]
    public void InvalidAdapterFailsWhileBuildingTheModel(string name)
    {
        var builder = new ModelBuilder().Entity<Order>();
        Assert.Throws<ArgumentException>(() => builder.HasManySeq(o => o.Lines, name));
    }

    [Fact]
    public void RejectsComputedAndCapturedSelectors()
    {
        using var db = new Store();
        var other = new Order();
        var builder = new ModelBuilder().Entity<Order>();
        Assert.Throws<ArgumentException>(() => builder.HasManySeq(o => other.Lines));
        Assert.Throws<ArgumentException>(() => db.Orders.IncludeSeq(o => o.Lines.Add(new Line("A"))));
        Assert.Throws<ArgumentException>(() => db.Orders.IncludeSeq(o => other.Lines));
    }

    [Fact]
    public void AmbiguousAdaptersFailDuringConfiguration()
    {
        var builder = new ModelBuilder().Entity<Order>();
        builder.HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
        Assert.Throws<InvalidOperationException>(() => builder.HasManySeq(o => o.Lines, Order.CustomName));
        Assert.Throws<InvalidOperationException>(() => builder.HasManySeq(o => o.Other, "LinesNavigation"));
    }

    [Fact]
    public void UnmappedSequenceAndNonEfSourceFailBeforeEnumeration()
    {
        using var db = new Store();
        var error = Assert.Throws<InvalidOperationException>(() => db.Orders.IncludeSeq(o => o.Other));
        Assert.Contains("HasManySeq", error.Message);
        Assert.Throws<InvalidOperationException>(() => Array.Empty<Order>().AsQueryable().IncludeSeq(o => o.Lines));
    }

    private sealed record Product(string Name)
    {
        public int Id { get; init; }
    }

    private sealed record Line(string Sku)
    {
        public int Id { get; init; }
        public int OrderId { get; init; }
        public Product? Product { get; init; }
    }

    private sealed record Order
    {
        public const string CustomName = nameof(LineItems);
        private Seq<Line> lines = Seq<Line>.Empty;
        private Seq<Line> other = Seq<Line>.Empty;
        public int Id { get; init; }
        public Seq<Line> Lines => lines;
        public Seq<Line> Other => other;
        private ICollection<Line> OtherNavigation => new SeqNavigation<Line>(() => other, xs => other = xs);
        private ICollection<Line> LinesNavigation => new SeqNavigation<Line>(() => lines, xs => lines = xs);
        private ICollection<Line> LineItems => new SeqNavigation<Line>(() => lines, xs => lines = xs);
        public Order AddLine(Line line) => this with { lines = lines.Add(line) };
        public Order AddOther(Line line) => this with { other = other.Add(line) };
    }

    private class Store : Microsoft.EntityFrameworkCore.DbContext
    {
        public DbSet<Order> Orders => Set<Order>();

        public async Task Seed()
        {
            await Database.OpenConnectionAsync();
            await Database.EnsureCreatedAsync();
            Add(new Order().AddLine(new Line("A") { Product = new Product("widget") }));
            await SaveChangesAsync();
            ChangeTracker.Clear();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:");

        protected override void OnModelCreating(ModelBuilder model)
        {
            var order = model.Entity<Order>();
            order.Ignore(o => o.Other);
            order.HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
        }
    }

    private sealed class DualStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            var order = model.Entity<Order>();
            // Each line belongs to one of the two collections via its own optional FK.
            model.Entity<Line>().Ignore(l => l.OrderId);
            order.HasManySeq(o => o.Lines).WithOne().HasForeignKey("PrimaryOrderId").IsRequired(false);
            order.HasManySeq(o => o.Other).WithOne().HasForeignKey("OtherOrderId").IsRequired(false);
        }
    }

    private sealed class CustomStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            var order = model.Entity<Order>();
            order.Ignore(o => o.Other);
            order.HasManySeq(o => o.Lines, Order.CustomName).WithOne().HasForeignKey(l => l.OrderId);
        }
    }
}
