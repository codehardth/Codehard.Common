using Codehard.Common.DomainModel.Types;
using Codehard.Infrastructure.EntityFramework.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Infrastructure.EntityFramework.Tests;

public sealed class SnapshotIsolationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MovingPriceToWasPricePreservesTheOriginalAmount(bool tracked)
    {
        using var db = Store.Seed();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        var after = before with { WasPrice = before.Price, Price = new(150m, Currency.Thb) };

        db.ApplyScalarChanges(before, after);
        var saved = db.SaveAndReload();

        Assert.Equal(150m, saved.Price.Amount);
        Assert.Equal(100m, saved.WasPrice!.Amount);
    }

    [Fact]
    public void ReplacementCapturesAllOwnedValuesBeforeUpdatingAnyChild()
    {
        using var db = Store.Seed();
        var product = db.Products.Include(x => x.Lines).Single();
        var first = product.Lines.Single(x => x.Code == "A");
        var second = product.Lines.Single(x => x.Code == "B");

        db.Entry(product).Collection(p => p.Lines).ReplaceChildren(
        [
            first with { Price = new(150m, Currency.Thb), WasPrice = first.Price },
            second with { WasPrice = first.Price },
            new Line("C") { WasPrice = first.Price }
        ]);

        var lines = db.SaveAndReload().Lines;
        Assert.Equal(3, lines.Count);
        Assert.Equal(150m, lines.Single(x => x.Code == "A").Price.Amount);
        Assert.Equal(200m, lines.Single(x => x.Code == "B").Price.Amount);
        Assert.All(lines, line => Assert.Equal(100m, line.WasPrice!.Amount));
    }

    [Fact]
    public void AddedRootCanChangeAlternateKeyUntilFirstSave()
    {
        using var db = new Store();
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var product = new Product { Code = "A" };
        db.Add(product);

        var entry = db.ApplyScalarChanges(product, product with { Code = "B", Price = new(150m, Currency.Thb) });

        Assert.Same(product, entry.Entity);
        Assert.Equal(EntityState.Added, entry.State);
        Assert.Null(db.Products.Local.FindEntry(nameof(Product.Code), "A"));
        Assert.Same(product, db.Products.Local.FindEntry(nameof(Product.Code), "B")!.Entity);

        db.SaveChanges();
        Assert.Equal(EntityState.Unchanged, entry.State);
        Assert.Throws<InvalidOperationException>(() =>
            db.ApplyScalarChanges(product, product with { Code = "C" }));
        Assert.False(db.ChangeTracker.HasChanges());

        db.ChangeTracker.Clear();
        var saved = db.Products.AsNoTracking().Single();
        Assert.Equal("B", saved.Code);
        Assert.Equal(150m, saved.Price.Amount);
    }

    [Fact]
    public void AddedRootStillRejectsPrimaryKeyChanges()
    {
        using var db = new Store();
        var product = new Product { Code = "A" };
        var entry = db.Add(product);

        Assert.Throws<ArgumentException>(() =>
            db.ApplyScalarChanges(product, product with { Id = 42, Code = "B" }));

        Assert.Equal(EntityState.Added, entry.State);
        Assert.True(entry.Property(x => x.Id).IsTemporary);
        Assert.Equal("A", product.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangingAnAlternateKeyFailsBeforeEditingTheRoot(bool tracked)
    {
        using var db = Store.Seed();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        var after = before with { Code = "changed", Alias = "changed", Price = new(150m, Currency.Thb) };

        Assert.Throws<InvalidOperationException>(() => db.ApplyScalarChanges(before, after));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal("original", before.Alias);
        Assert.Equal(100m, before.Price.Amount);
    }

    [Fact]
    public void InvalidAlternateKeyOnLastChildLeavesWholeCollectionUnchanged()
    {
        using var db = Store.Seed();
        var product = db.Products.Include(x => x.Lines).Single();
        var first = product.Lines.Single(x => x.Code == "A");
        var second = product.Lines.Single(x => x.Code == "B");

        Assert.Throws<InvalidOperationException>(() =>
            db.Entry(product).Collection(x => x.Lines).ReplaceChildren(
            [
                first with { Price = new(150m, Currency.Thb) },
                new Line("C"),
                second with { Code = "changed" }
            ]));

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(2, product.Lines.Count);
        Assert.Equal(100m, first.Price.Amount);
        Assert.Equal(0, db.SaveChanges());
    }

    [Fact]
    public void UniqueIndexCanChangeWhileAlternateKeyStaysTheSame()
    {
        using var db = Store.Seed();
        var product = db.Products.Single();
        db.ApplyScalarChanges(product, product with { Alias = "new" });
        Assert.Equal("new", db.SaveAndReload().Alias);
    }

    private sealed record Product
    {
        public int Id { get; init; }
        public string Code { get; init; } = "product";
        public string Alias { get; init; } = "original";
        public Money Price { get; init; } = new(100m, Currency.Thb);
        public Money? WasPrice { get; init; }
        public List<Line> Lines { get; init; } = [];
    }

    private sealed record Line(string Code)
    {
        public int Id { get; init; }
        public int ProductId { get; init; }
        public Money Price { get; init; } = new(100m, Currency.Thb);
        public Money? WasPrice { get; init; }
    }

    private sealed class Store : DbContext
    {
        public DbSet<Product> Products => Set<Product>();

        public static Store Seed()
        {
            var db = new Store();
            db.Database.OpenConnection();
            db.Database.EnsureCreated();
            db.Add(new Product { Lines = [new("A"), new("B") { Price = new(200m, Currency.Thb) }] });
            db.SaveChanges();
            db.ChangeTracker.Clear();
            return db;
        }

        public Product SaveAndReload()
        {
            SaveChanges();
            ChangeTracker.Clear();
            return Products.AsNoTracking().Include(x => x.Lines).Single();
        }

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseSqlite("Data Source=:memory:");

        protected override void OnModelCreating(ModelBuilder model)
        {
            var product = model.Entity<Product>();
            product.HasAlternateKey(x => x.Code);
            product.HasIndex(x => x.Alias).IsUnique();
            product.MapMoneyPropertiesToOwnedEntity();
            product.HasMany(x => x.Lines).WithOne().HasForeignKey(x => x.ProductId);
            model.Entity<Line>().HasAlternateKey(x => new { x.ProductId, x.Code });
            model.Entity<Line>().MapMoneyPropertiesToOwnedEntity();
        }
    }
}
