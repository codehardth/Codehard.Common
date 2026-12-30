using System.Collections;
using Codehard.Common.DomainModel.Types;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class SeqNavigationTests
{
    [Fact]
    public void MembershipUsesReferenceIdentityEvenForEqualRecords()
    {
        var lines = Seq<Line>.Empty;
        var view = new SeqNavigation<Line>(() => lines, value => lines = value);
        var first = new Line("A");
        var equal = first with { };
        Assert.Equal(first, equal);

        view.Add(first);
        view.Add(first);
        Assert.Single(view);
        // Exercise ICollection.Contains directly. The records compare equal by value.
        var containsEqualCopy = view.Contains(equal);
        Assert.False(containsEqualCopy);
        Assert.False(view.Remove(equal));

        view.Add(equal);
        Assert.Equal(2, lines.Count);
        Assert.True(view.Remove(first));
        Assert.Same(equal, Assert.Single(view));
        var containsRemoved = view.Contains(first);
        Assert.False(containsRemoved);
    }

    [Fact]
    public void ExistingViewReadsLatestSequenceAndEnumeratorsKeepTheirSnapshot()
    {
        var first = new Line("A");
        var second = new Line("B");
        var lines = Seq<Line>.Empty.Add(first);
        var view = new SeqNavigation<Line>(() => lines, value => lines = value);
        var iterator = ((IEnumerable)view).GetEnumerator();

        lines = lines.Add(second);
        Assert.True(iterator.MoveNext());
        Assert.Same(first, iterator.Current);
        Assert.False(iterator.MoveNext());

        var copy = new Line[3];
        view.CopyTo(copy, 1);
        Assert.Null(copy[0]);
        Assert.Same(first, copy[1]);
        Assert.Same(second, copy[2]);
        view.Clear();
        Assert.True(lines.IsEmpty);
        Assert.False(view.IsReadOnly);
    }

    [Fact]
    public void RemovingAMiddleItemKeepsOrderAndPreviousSnapshot()
    {
        var lines = Seq<Line>.Empty.Add(new("A")).Add(new("B")).Add(new("C"));
        var before = lines;
        var view = new SeqNavigation<Line>(() => lines, value => lines = value);
        Assert.True(view.Remove(view.ElementAt(1)));
        Assert.Equal(new[] { "A", "C" }, view.Select(x => x.Sku).ToArray());
        Assert.Equal(3, before.Count);
    }

    [Fact]
    public void RejectsInvalidCallbacksAndNullEntities()
    {
        var lines = Seq<Line>.Empty;
        Assert.Throws<ArgumentNullException>(() => new SeqNavigation<Line>(null!, xs => lines = xs));
        Assert.Throws<ArgumentNullException>(() => new SeqNavigation<Line>(() => lines, null!));
        var view = new SeqNavigation<Line>(() => lines, xs => lines = xs);
        Assert.Throws<ArgumentNullException>(() => view.Add(null!));
        Assert.True(lines.IsEmpty);
    }

    [Fact]
    public void NavigationOnARecordCopyWritesOnlyToTheCopy()
    {
        using var store = new Store();
        var original = new Order().AddLine(new Line("A"));
        var firstView = store.Items(original).CurrentValue!;
        var copy = original with { };
        var view = (ICollection<Line>)store.Items(copy).CurrentValue!;

        view.Add(new Line("B"));

        Assert.Single(firstView);
        Assert.Equal(1, original.Lines.Count);
        Assert.Equal(2, copy.Lines.Count);
    }

    [Fact]
    public async Task InsertAndNoTrackingIncludeKeepEqualNewRecordsDistinct()
    {
        using var store = new Store();
        await store.Seed("same", "same");

        var loaded = await store.Orders.AsNoTracking().Include(Order.Navigation).SingleAsync();

        Assert.Empty(store.ChangeTracker.Entries());
        Assert.Equal(2, loaded.Lines.Count);
        Assert.Equal(2, loaded.Lines.Map(l => l.Id).AsEnumerable().Distinct().Count());
        Assert.All(loaded.Lines, l => Assert.Equal(loaded.Id, l.OrderId));
    }

    [Fact]
    public async Task ExplicitLoadAndRelationshipFixupUpdateTheOwnersSequence()
    {
        using var store = new Store();
        await store.Seed("A");
        var order = await store.Orders.SingleAsync();
        var items = store.Items(order);
        Assert.False(items.IsLoaded);
        Assert.Throws<InvalidOperationException>(() => items.ReplaceChildren(Seq<Line>.Empty));

        await items.LoadAsync();
        var snapshot = order.Lines;
        var newLine = new Line("B") { OrderId = order.Id };
        store.Add(newLine);
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal(1, snapshot.Count);
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();
        Assert.Equal(2, (await store.Reload()).Lines.Count);
    }

    [Fact]
    public async Task ScalarEditWithUnloadedSequencePreservesStoredLines()
    {
        using var store = new Store();
        await store.Seed("A", "B");
        var original = await store.Orders.AsNoTracking().SingleAsync();
        Assert.True(original.Lines.IsEmpty);

        var entry = store.ApplyScalarChanges(original, original with { Label = "edited" });
        Assert.False(store.Items(entry.Entity).IsLoaded);
        Assert.Empty(store.ChangeTracker.Entries<Line>());
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();

        var saved = await store.Reload();
        Assert.Equal("edited", saved.Label);
        Assert.Equal(2, saved.Lines.Count);
    }

    [Fact]
    public async Task ReplacementUpdatesOwnedMoneyAddsEqualRowsAndDeletesOnlyMissingChildren()
    {
        using var store = new Store();
        await store.Seed("edit", "remove", "keep");
        var before = await store.Reload();
        var price = new Money(150m, Currency.Usd);
        var desired = before.ChangePrice("edit", price).RemoveLine("remove")
            .AddLine(new Line("new")).AddLine(new Line("new"));
        var tracked = await store.Orders.Include(Order.Navigation).SingleAsync();

        store.Items(tracked).ReplaceChildren(desired.Lines);
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();

        var saved = await store.Reload();
        var lines = saved.Lines.AsEnumerable();
        Assert.Equal(4, saved.Lines.Count);
        Assert.Equal(2, lines.Count(l => l.Sku == "new"));
        Assert.All(lines, line => Assert.Equal(saved.Id, line.OrderId));
        Assert.Equal(price, lines.Single(l => l.Sku == "edit").Price);
        Assert.Equal(before.Lines.AsEnumerable().Single(l => l.Sku == "keep").Id,
            lines.Single(l => l.Sku == "keep").Id);
        Assert.False(await store.Set<Line>().AnyAsync(l => l.Sku == "remove"));
        Assert.Equal(3, before.Lines.Count);
        Assert.Equal(100m, before.Lines.AsEnumerable().Single(l => l.Sku == "edit").Price.Amount);
        Assert.All(desired.Lines.Filter(l => l.Sku == "new"), line => Assert.Equal(0, line.Id));
    }

    [Fact]
    public async Task ReplacementCanReuseATrackedPriceAcrossSequenceItems()
    {
        using var store = new Store();
        await store.Seed("A", "B");
        var order = await store.Orders.Include(Order.Navigation).SingleAsync();
        var first = order.Lines.AsEnumerable().Single(l => l.Sku == "A");
        var second = order.Lines.AsEnumerable().Single(l => l.Sku == "B");
        var desired = Seq<Line>.Empty
            .Add(first with { Price = new(150m, Currency.Thb), WasPrice = first.Price })
            .Add(second with { WasPrice = first.Price })
            .Add(new Line("C") { WasPrice = first.Price });

        store.Items(order).ReplaceChildren(desired);
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();

        var saved = await store.Reload();
        Assert.Equal(3, saved.Lines.Count);
        Assert.Equal(150m, saved.Lines.AsEnumerable().Single(l => l.Sku == "A").Price.Amount);
        Assert.All(saved.Lines, l => Assert.Equal(100m, l.WasPrice!.Amount));
    }

    [Fact]
    public async Task NoOpAndExplicitEmptyReplacementHaveDifferentEffects()
    {
        using var store = new Store();
        await store.Seed("A", "B");
        var order = await store.Orders.Include(Order.Navigation).SingleAsync();
        var items = store.Items(order);

        items.ReplaceChildren(order.Lines.Map(l => l with { }));
        Assert.Equal(0, await store.SaveChangesAsync());

        items.ReplaceChildren(Seq<Line>.Empty);
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();
        Assert.False(await store.Set<Line>().AnyAsync());
        Assert.True((await store.Reload()).Lines.IsEmpty);
    }

    [Fact]
    public async Task PredicateOnMappedNavigationRunsOnTheServer()
    {
        using var store = new Store();
        await store.Seed("A");
        var query = store.Orders.Where(o =>
            EF.Property<ICollection<Line>>(o, Order.Navigation).Any(l => l.Sku == "A"));

        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(1, await query.CountAsync());
    }

    private sealed record Line(string Sku)
    {
        public int Id { get; init; }
        public int OrderId { get; init; }
        public Money Price { get; init; } = new(100m, Currency.Thb);
        public Money? WasPrice { get; init; }
    }

    private sealed record Order
    {
        public const string Navigation = nameof(LineItems);
        private Seq<Line> lines = Seq<Line>.Empty;
        public int Id { get; init; }
        public string Label { get; init; } = "";
        public Seq<Line> Lines => lines;
        private ICollection<Line> LineItems => new SeqNavigation<Line>(() => lines, xs => lines = xs);

        public Order AddLine(Line line) => this with { lines = lines.Add(line) };
        public Order RemoveLine(string sku) => this with { lines = lines.Filter(l => l.Sku != sku).Strict() };
        public Order ChangePrice(string sku, Money price) =>
            this with { lines = lines.Map(l => l.Sku == sku ? l with { Price = price } : l).Strict() };
    }

    private sealed class Store : Microsoft.EntityFrameworkCore.DbContext
    {
        public DbSet<Order> Orders => Set<Order>();

        public Microsoft.EntityFrameworkCore.ChangeTracking.CollectionEntry<Order, Line> Items(Order order) =>
            Entry(order).Collection<Line>(Order.Navigation);

        public Task<Order> Reload() => Orders.AsNoTracking().Include(Order.Navigation).SingleAsync();

        public async Task Seed(params string[] skus)
        {
            await Database.OpenConnectionAsync();
            await Database.EnsureCreatedAsync();
            var order = new Order();
            foreach (var sku in skus)
                order = order.AddLine(new Line(sku));
            Add(order);
            await SaveChangesAsync();
            ChangeTracker.Clear();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:");

        protected override void OnModelCreating(ModelBuilder model)
        {
            var order = model.Entity<Order>();
            order.Ignore(o => o.Lines);
            order.HasMany<Line>(Order.Navigation).WithOne().HasForeignKey(l => l.OrderId);
            model.Entity<Line>().MapMoneyPropertiesToOwnedEntity();
        }
    }
}
