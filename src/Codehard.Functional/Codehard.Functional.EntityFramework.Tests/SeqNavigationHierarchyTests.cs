using LanguageExt;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public sealed class SeqNavigationHierarchyTests
{
    [Fact]
    public void HiddenSequenceCannotLoadTheBaseCollectionForReplacement()
    {
        using var db = new HierarchyStore();
        db.Seed(new HiddenOrder());

        var error = Assert.Throws<InvalidOperationException>(() =>
            db.Set<HiddenOrder>().AsNoTracking().IncludeSeq(o => o.Lines));
        Assert.Contains(nameof(HiddenOrder), error.Message);
        Assert.Throws<InvalidOperationException>(() =>
            db.Set<Order>().OfType<HiddenOrder>().IncludeSeq(o => o.Lines));

        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(2, db.Set<Line>().Count());
        Assert.Equal(2, db.Set<Order>().IncludeSeq(o => o.Lines).Single().Lines.Count);
    }

    [Fact]
    public void HiddenSequenceCannotReuseTheInheritedAdapterByConvention()
    {
        var builder = new ModelBuilder().Entity<HiddenOrder>();
        Assert.Throws<ArgumentException>(() => builder.HasManySeq(o => o.Lines));
    }

    [Fact]
    public void ExplicitAdapterForHiddenPropertyLoadsOnlyItsOwnLines()
    {
        using var db = new SeparateStore();
        var order = new HiddenOrder();
        order.AddSpecialLine();
        db.Seed(order);

        var derived = db.Set<HiddenOrder>().AsNoTracking().IncludeSeq(o => o.Lines).Single();
        Assert.Single(derived.Lines);
        Assert.True(((Order)derived).Lines.IsEmpty);

        var original = db.Set<Order>().AsNoTracking().IncludeSeq(o => o.Lines).Single();
        Assert.Equal(2, original.Lines.Count);
        Assert.True(((HiddenOrder)original).Lines.IsEmpty);
    }

    [Fact]
    public void InheritedAndOverriddenGettersShareTheBaseMapping()
    {
        using var db = new HierarchyStore();
        db.Seed(new InheritedOrder());
        db.Seed(new OverrideOrder());

        var inherited = db.Set<InheritedOrder>().AsNoTracking().IncludeSeq(o => o.Lines).Single();
        var overridden = db.Set<Order>().OfType<OverrideOrder>().IncludeSeq(o => o.Lines).Single();

        Assert.Equal(2, inherited.Lines.Count);
        Assert.Equal(2, overridden.Lines.Count);
        Assert.True(db.Entry(overridden).Collection(Order.Navigation).IsLoaded);
    }

    [Fact]
    public void ConcreteEntityCanMapAPrivateAdapterDeclaredOnAnUnmappedBase()
    {
        using var db = new ConcreteStore();
        db.Seed(new InheritedOrder());

        var order = db.Set<InheritedOrder>().IncludeSeq(o => o.Lines).Single();
        Assert.Equal(2, order.Lines.Count);
        Assert.True(db.Entry(order).Collection(Order.Navigation).IsLoaded);
    }

    [Fact]
    public void SharedTypeQueryKeepsItsNamedEntityMetadata()
    {
        using var db = new NamedStore();
        db.Seed(new Order(), "Named");

        var order = db.Set<Order>("Named").Where(o => o.Id > 0)
            .AsNoTracking().IncludeSeq(o => o.Lines).Single();

        Assert.Equal(2, order.Lines.Count);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task NativeIncludeByAdapterNameWorksInCompiledQueries()
    {
        using var db = new HierarchyStore();
        db.Seed(new Order());

        var sync = EF.CompileQuery((HierarchyStore context, int id) =>
            context.Set<Order>().AsNoTracking().Include(Order.Navigation).Single(o => o.Id == id));
        var asyncQuery = EF.CompileAsyncQuery((HierarchyStore context, int id) =>
            context.Set<Order>().AsNoTracking().Include(Order.Navigation).Single(o => o.Id == id));

        Assert.Equal(2, sync(db, 1).Lines.Count);
        Assert.Equal(2, (await asyncQuery(db, 1)).Lines.Count);
    }

    [Fact]
    public void SeqQueriesKeepInheritedAndOverriddenMappingsWithoutAnOptionTranslator()
    {
        using var db = new HierarchyStore();
        db.Seed(new InheritedOrder());
        db.Seed(new OverrideOrder());

        Assert.True(db.Set<InheritedOrder>().Any(o => o.Lines.Exists(l => l.Id > 0)));
        Assert.Equal(2, db.Set<Order>().OfType<OverrideOrder>().Select(o => o.Lines.Count).Single());
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void HiddenPropertyCannotUseTheBasePredicateMapping()
    {
        using var db = new HierarchyStore();
        db.Seed(new HiddenOrder());

        var query = db.Set<HiddenOrder>().Where(o => o.Lines.Exists(l => l.Id > 0));
        Assert.Throws<InvalidOperationException>(() => query.ToQueryString());
    }

    [Fact]
    public void SeparateHiddenAndBasePropertiesTranslateToIndependentCounts()
    {
        using var db = new SeparateStore();
        var order = new HiddenOrder();
        order.AddSpecialLine();
        db.Seed(order);

        Assert.Equal(1, db.Set<HiddenOrder>().Select(o => o.Lines.Count).Single());
        Assert.Equal(2, db.Set<Order>().Select(o => o.Lines.Count).Single());
    }

    [Fact]
    public void NamedRootTranslatesPredicatesAndProjections()
    {
        using var db = new NamedStore();
        db.Seed(new Order(), "Named");

        var query = db.Set<Order>("Named").AsNoTracking()
            .Where(o => o.Lines.Exists(l => l.Id > 0)).Select(o => o.Lines.Count);
        Assert.Contains("EXISTS", query.ToQueryString());
        Assert.Equal(2, query.Single());
    }

    [Fact]
    public void InterfaceCastUsesBaseImplementationEvenWhenADerivedMappingHidesIt()
    {
        using var db = new SeparateStore();
        var order = new HiddenOrder();
        order.AddSpecialLine();
        db.Seed(order);

        var counts = db.Set<HiddenOrder>().Select(o => new
        {
            ViaInterface = ((IHasLines)o).Lines.Count,
            ViaBase = ((Order)o).Lines.Count,
            ViaDerived = o.Lines.Count
        }).Single();
        Assert.Equal(2, counts.ViaInterface);
        Assert.Equal(2, counts.ViaBase);
        Assert.Equal(1, counts.ViaDerived);
    }

    [Fact]
    public void InterfaceCastPreservesNamedRoot()
    {
        using var db = new NamedStore();
        db.Seed(new Order(), "Named");
        Assert.Equal(2, db.Set<Order>("Named").Select(o => ((IHasLines)o).Lines.Count).Single());
    }

    private sealed class Line
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
    }

    private interface IHasLines
    {
        Seq<Line> Lines { get; }
    }

    private class Order : IHasLines
    {
        public const string Navigation = nameof(LinesNavigation);
        private Seq<Line> lines = Seq<Line>.Empty;
        public int Id { get; set; }
        public virtual Seq<Line> Lines => lines;
        private ICollection<Line> LinesNavigation => new SeqNavigation<Line>(() => lines, xs => lines = xs);
        public void AddLine() => lines = lines.Add(new Line());
    }

    private sealed class InheritedOrder : Order;

    private sealed class OverrideOrder : Order
    {
        public override Seq<Line> Lines => base.Lines;
    }

    private sealed class HiddenOrder : Order
    {
        public const string SpecialNavigation = nameof(SpecialItems);
        private Seq<Line> special = Seq<Line>.Empty;
        public new Seq<Line> Lines => special;
        private ICollection<Line> SpecialItems => new SeqNavigation<Line>(() => special, xs => special = xs);
        public void AddSpecialLine() => special = special.Add(new Line());
    }

    private abstract class Store : Microsoft.EntityFrameworkCore.DbContext
    {
        protected Store()
        {
            Database.OpenConnection();
            Database.EnsureCreated();
        }

        public void Seed<T>(T order, string? name = null) where T : Order
        {
            order.AddLine();
            order.AddLine();
            var orders = name == null ? Set<T>() : Set<T>(name);
            orders.Add(order);
            SaveChanges();
            ChangeTracker.Clear();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:").AddSeqTranslator();
    }

    private sealed class HierarchyStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Order>().HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
            model.Entity<InheritedOrder>();
            model.Entity<OverrideOrder>();
            model.Entity<HiddenOrder>();
        }
    }

    private sealed class ConcreteStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<InheritedOrder>().HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
    }

    private sealed class SeparateStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Line>().Ignore(l => l.OrderId);
            model.Entity<Order>().HasManySeq(o => o.Lines)
                .WithOne().HasForeignKey("BaseId").IsRequired(false);
            model.Entity<HiddenOrder>().HasManySeq(o => o.Lines, HiddenOrder.SpecialNavigation)
                .WithOne().HasForeignKey("SpecialId").IsRequired(false);
        }
    }

    private sealed class NamedStore : Store
    {
        protected override void OnModelCreating(ModelBuilder model) =>
            model.SharedTypeEntity<Order>("Named").HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
    }
}
