using Codehard.Common.DomainModel.Types;
using Codehard.Infrastructure.EntityFramework.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Codehard.Infrastructure.EntityFramework.Tests;

public sealed class OwnedAndComplexChangeTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private static readonly Money Original = new(100m, Currency.Thb);
    private static readonly Money Revised = new(150m, Currency.Usd);

    public OwnedAndComplexChangeTests() => connection.Open();
    public void Dispose() => connection.Dispose();

    private Store Open() => new(connection);

    private void Seed(bool hasDiscount = false)
    {
        using var db = Open();
        db.Database.EnsureCreated();
        db.Add(new Product
        {
            Price = Original with { },
            Discount = hasDiscount ? Original with { } : null,
            Lines = new() { new Line { Price = Original with { } } }
        });
        db.SaveChanges();
    }

    private Product Reload()
    {
        using var db = Open();
        return db.Products.AsNoTracking().Include(x => x.Lines).Single();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarEditIncludesMoneyAndNestedValues(bool tracked)
    {
        Seed();
        using var db = Open();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        var after = before with
        {
            Name = "updated",
            Price = Revised with { },
            Details = new Details("new", new Size(42)),
            Shipping = new Shipping { Fee = Revised with { }, Service = "express" }
        };

        db.ApplyScalarChanges(before, after);
        db.SaveChanges();

        var saved = Reload();
        Assert.Equal("updated", saved.Name);
        Assert.Equal(Revised, saved.Price);
        Assert.Equal(after.Details, saved.Details);
        Assert.Equal("express", saved.Shipping.Service);
        Assert.Equal(Revised, saved.Shipping.Fee);
        if (!tracked)
        {
            Assert.Equal(Original, before.Price);
            Assert.Equal(Original, before.Shipping.Fee);
            Assert.Equal("old", before.Details.Name);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OptionalOwnedReferenceCanBeAddedOrRemoved(bool tracked, bool remove)
    {
        Seed(hasDiscount: remove);
        using var db = Open();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        Money? expected = remove ? null : Revised with { };
        db.ApplyScalarChanges(before, before with { Discount = expected });
        db.SaveChanges();
        Assert.Equal(expected, Reload().Discount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReapplyingEqualValuesDoesNotWrite(bool tracked)
    {
        Seed();
        using var db = Open();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        var after = before with { Price = Original with { }, Details = before.Details with { } };
        db.ApplyScalarChanges(before, after);
        Assert.Equal(0, db.SaveChanges());
    }

    [Fact]
    public void ReplacementPersistsValuesOnExistingAndNewLines()
    {
        Seed();
        using var db = Open();
        var product = db.Products.Include(p => p.Lines).Single();
        var existing = product.Lines.Single();
        var edit = existing with
        {
            Name = "edited", Price = Revised with { }, Details = new Details("blue", new Size(15)),
            Shipping = new Shipping { Service = "express", Fee = Revised with { } }
        };
        var added = new Line
        {
            Name = "added", Price = Revised with { }, Details = new Details("green", new Size(20)),
            Shipping = new Shipping { Service = "mail", Fee = new Money(9, Currency.Thb) }
        };
        db.Entry(product).Collection(x => x.Lines).ReplaceChildren(new[] { edit, added });
        db.SaveChanges();

        var lines = Reload().Lines;
        Assert.Equal(2, lines.Count);
        foreach (var expected in new[] { edit, added })
        {
            var line = lines.Single(x => x.Name == expected.Name);
            Assert.Equal(expected.Price, line.Price);
            Assert.Equal(expected.Details, line.Details);
            Assert.Equal(expected.Shipping, line.Shipping);
        }
        Assert.Equal(0, added.Id);
        Assert.Equal(0, added.ProductId);
    }

    [Fact]
    public void ComplexOnlyEditDoesNotOverwriteAScalarWithTheSameName()
    {
        Seed();
        using var db = Open();
        var product = db.Products.Include(p => p.Lines).Single();
        var line = product.Lines.Single();
        var edit = line with { Details = new Details("blue", new Size(10)) };
        db.Entry(product).Collection(p => p.Lines).ReplaceChildren(new[] { edit });
        db.SaveChanges();
        var saved = Reload().Lines.Single();
        Assert.Equal("line", saved.Name);
        Assert.Equal(edit.Details, saved.Details);
    }

    [Fact]
    public void OnlyChangingThePriceTwiceKeepsOneTrackedOwner()
    {
        Seed();
        using var db = Open();
        var before = db.Products.AsNoTracking().Include(x => x.Lines).Single();
        var after = before with { Price = Revised with { } };
        var result = db.ApplyScalarChanges(before, after);
        db.ApplyScalarChanges(before, after);
        Assert.Same(after, result.Entity);
        Assert.Empty(db.ChangeTracker.Entries<Line>());
        db.SaveChanges();
        Assert.Equal(Revised, Reload().Price);
    }

    [Fact]
    public void EquivalentChildValuesDoNotWrite()
    {
        Seed();
        using var db = Open();
        var product = db.Products.Include(p => p.Lines).Single();
        var line = product.Lines.Single();
        var edit = line with { Price = Original with { }, Details = new Details() };
        db.Entry(product).Collection(p => p.Lines).ReplaceChildren(new[] { edit });
        Assert.Equal(0, db.SaveChanges());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionalComplexAndOwnedValuesCanBeAddedAndCleared(bool tracked)
    {
        Seed();
        using var db = Open();
        foreach (var remove in new[] { false, true })
        {
            db.ChangeTracker.Clear();
            var root = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
            var extra = remove ? null : new Extra { Code = "optional" };
            var discount = remove ? null : Revised with { };
            db.ApplyScalarChanges(root, root with { Extra = extra });
            db.SaveChanges();
            db.ChangeTracker.Clear();
            var owner = db.Products.Include(p => p.Lines).Single();
            var edit = owner.Lines.Single() with { Extra = extra, Discount = discount };
            db.Entry(owner).Collection(p => p.Lines).ReplaceChildren(new[] { edit });
            db.SaveChanges();
            var saved = Reload();
            Assert.Equal(extra, saved.Extra);
            Assert.Equal(extra, saved.Lines.Single().Extra);
            Assert.Equal(discount, saved.Lines.Single().Discount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnedConcurrencyTokenUsesTheOriginalAmount(bool tracked)
    {
        Seed(hasDiscount: true);
        using var db = Open();
        var before = tracked ? db.Products.Single() : db.Products.AsNoTracking().Single();
        using (var other = Open())
        {
            var product = other.Products.Single();
            other.Entry(product).Reference(p => p.Discount).TargetEntry!
                .Property(nameof(Money.Amount)).CurrentValue = 120m;
            other.SaveChanges();
        }

        db.ApplyScalarChanges(before, before with { Discount = Revised with { } });
        Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());
        Assert.Equal(120m, Reload().Discount!.Amount);
    }

    [Fact]
    public void ChangingOnlyAnExistingChildPriceUpdatesItsOwnedEntry()
    {
        Seed();
        using var db = Open();
        var product = db.Products.Include(p => p.Lines).Single();
        var line = product.Lines.Single();
        var edited = line with { Price = Revised with { } };
        db.Entry(product).Collection(p => p.Lines).ReplaceChildren(new[] { edited });
        db.SaveChanges();
        Assert.Equal(Revised, Reload().Lines.Single().Price);
    }

    [Fact]
    public void EditingAnAddedProductPreservesGeneratedKeysAndInsertsItsOwnedValues()
    {
        using var db = Open();
        db.Database.EnsureCreated();
        var product = new Product { Price = Original with { } };
        db.Add(product);
        var next = product with { Price = Revised with { }, Discount = Original with { } };
        db.ApplyScalarChanges(product, next);
        db.SaveChanges();

        var saved = Reload();
        Assert.Equal(Revised, saved.Price);
        Assert.Equal(Original, saved.Discount);
    }

    private sealed record Extra
    {
        public required string Code { get; init; }
    }

    private sealed record Details
    {
        public string Name { get; init; } = "old";
        public Size Size { get; init; } = new(1);
        public Details() { }
        public Details(string name, Size size) => (Name, Size) = (name, size);
    }

    private sealed record Size(int Value);

    private sealed record Shipping
    {
        public string Service { get; init; } = "regular";
        public Money Fee { get; init; } = Original with { };
    }

    private sealed record Product
    {
        public int Id { get; init; }
        public string Name { get; init; } = "product";
        public required Money Price { get; init; }
        public Money? Discount { get; init; }
        public Extra? Extra { get; init; }
        public Details Details { get; init; } = new();
        public Shipping Shipping { get; init; } = new();
        public List<Line> Lines { get; init; } = new();
    }

    private sealed record Line
    {
        public int Id { get; init; }
        public int ProductId { get; init; }
        public Money? Discount { get; init; }
        public string Name { get; init; } = "line";
        public required Money Price { get; init; }
        public Extra? Extra { get; init; }
        public Details Details { get; init; } = new();
        public Shipping Shipping { get; init; } = new();
    }

    private sealed class Store(SqliteConnection connection) : DbContext
    {
        public DbSet<Product> Products => Set<Product>();
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSqlite(connection);

        protected override void OnModelCreating(ModelBuilder model)
        {
            var product = model.Entity<Product>();
            product.MapMoneyPropertiesToOwnedEntity();
            product.OwnsOne(p => p.Discount, discount =>
            {
                discount.ToTable("Discounts");
                discount.Property(d => d.Amount).IsConcurrencyToken();
            });
            product.ComplexProperty(p => p.Extra);
            product.ComplexProperty(p => p.Details).ComplexProperty(d => d.Size);
            product.OwnsOne(p => p.Shipping).MapMoneyPropertiesToOwnedEntity();
            product.HasMany(p => p.Lines).WithOne().HasForeignKey(l => l.ProductId);

            var line = model.Entity<Line>();
            line.MapMoneyPropertiesToOwnedEntity();
            line.ComplexProperty(l => l.Extra);
            line.ComplexProperty(l => l.Details).ComplexProperty(d => d.Size);
            line.OwnsOne(l => l.Shipping).MapMoneyPropertiesToOwnedEntity();
        }
    }
}
