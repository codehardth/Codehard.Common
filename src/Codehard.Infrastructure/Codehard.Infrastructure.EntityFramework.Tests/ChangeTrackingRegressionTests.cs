using Codehard.Infrastructure.EntityFramework.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Codehard.Infrastructure.EntityFramework.Tests;

public sealed class ChangeTrackingRegressionTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly Records db;

    public ChangeTrackingRegressionTests()
    {
        connection.Open();
        db = new Records(connection);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
    }

    private Parent Seed(params string[] names)
    {
        var parent = new Parent { Items = names.Select(n => new Child(n)).ToList() };
        db.Add(parent);
        db.Entry(parent).Property("Note").CurrentValue = "keep";
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return parent;
    }

    [Fact]
    public void DetachedEditTracksOnlyTheRootAndPreservesTheSnapshot()
    {
        var before = Seed("first", "second");
        var after = db.Set<Parent>().AsNoTracking().Single() with { Name = "after" };
        Assert.Empty(after.Items);

        var entry = db.ApplyScalarChanges(before, after);
        db.ApplyScalarChanges(before, after);

        Assert.Single(db.ChangeTracker.Entries());
        Assert.Equal("Name", Assert.Single(entry.Properties.Where(p => p.IsModified)).Metadata.Name);
        Assert.Equal(1, db.SaveChanges());
        db.ChangeTracker.Clear();

        Assert.Equal("before", before.Name);
        Assert.Equal("after", db.Set<Parent>().Single().Name);
        Assert.Equal("keep", db.Set<Parent>().Select(p => EF.Property<string>(p, "Note")).Single());
        Assert.Equal(2, db.Set<Child>().Count());
    }

    [Fact]
    public void NoOpCopyDoesNotWrite()
    {
        var before = Seed("child");
        db.ApplyScalarChanges(before, before with { });
        Assert.Equal(0, db.SaveChanges());
    }

    [Fact]
    public void RepeatedTrackedEditsKeepTheOriginalBaseline()
    {
        Seed();
        var tracked = db.Set<Parent>().Single();
        var after = tracked with { Name = "after" };
        db.ApplyScalarChanges(tracked, after);
        var entry = db.ApplyScalarChanges(tracked, after);
        Assert.Equal("before", entry.OriginalValues[nameof(Parent.Name)]);
        Assert.Equal(1, db.SaveChanges());
        db.ChangeTracker.Clear();
        Assert.Equal("after", db.Set<Parent>().Single().Name);
    }

    [Fact]
    public void EditingAnAddedRootStillInsertsTheGraph()
    {
        var parent = new Parent { Items = new List<Child> { new("child") } };
        db.Add(parent);
        var entry = db.ApplyScalarChanges(parent, parent with { Name = "after" });
        Assert.Equal(EntityState.Added, entry.State);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        var saved = db.Set<Parent>().Include(p => p.Items).Single();
        Assert.Equal("after", saved.Name);
        Assert.Equal("child", Assert.Single(saved.Items).Name);
    }

    [Fact]
    public void RejectsChangedAndUnsetRootKeys()
    {
        var before = Seed();
        Assert.Throws<ArgumentException>(() => db.ApplyScalarChanges(before, before with { Id = before.Id + 1 }));
        Assert.Throws<InvalidOperationException>(() => db.ApplyScalarChanges(new Parent(), new Parent()));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void StaleDetachedVersionFailsOptimisticConcurrency()
    {
        var original = Seed();
        using (var other = new Records(connection))
        {
            var tracked = other.Set<Parent>().Single();
            other.Entry(tracked).Property(p => p.Version).CurrentValue = 2;
            other.SaveChanges();
        }

        db.ApplyScalarChanges(original, original with { Name = "stale", Version = 2 });
        Assert.Throws<DbUpdateConcurrencyException>(() => db.SaveChanges());
    }

    [Fact]
    public void UnloadedCollectionCannotBeReplaced()
    {
        Seed("keep");
        var parent = db.Set<Parent>().Single();
        var collection = db.Entry(parent).Collection(p => p.Items);
        Assert.Throws<InvalidOperationException>(() => collection.ReplaceChildren(Array.Empty<Child>()));
        Assert.Equal(0, db.SaveChanges());
        Assert.Equal(1, db.Set<Child>().Count());
    }

    [Fact]
    public void ICollectionInsertsBothEqualRecordsWithUnsetGeneratedKeys()
    {
        Seed();
        var parent = db.Set<Parent>().Include(p => p.Items).Single();
        var desired = new[] { new Child("same"), new Child("same") };
        db.Entry(parent).Collection(p => p.Items).ReplaceChildren(desired);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        Assert.All(desired, child => Assert.Equal(0, child.Id));
        Assert.Equal(2, db.Set<Child>().Count(c => c.ParentId == parent.Id));
    }

    [Fact]
    public void MixedReplacementUpdatesInsertsAndUnlinksOptionalChildren()
    {
        var before = Seed("keep", "edit", "remove");
        var parent = db.Set<Parent>().Include(p => p.Items).Single();
        var edit = before.Items.Single(c => c.Name == "edit");
        var desired = new[]
        {
            edit with { Name = "edited" },
            new Child("new"),
            before.Items.Single(c => c.Name == "keep")
        };

        db.Entry(parent).Collection(p => p.Items).ReplaceChildren(desired);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var children = db.Set<Child>().ToList();
        Assert.Equal(4, children.Count);
        Assert.Null(children.Single(c => c.Name == "remove").ParentId);
        Assert.Equal(edit.Id, children.Single(c => c.Name == "edited").Id);
        Assert.Equal(new[] { "edited", "keep", "new" },
            children.Where(c => c.ParentId == parent.Id).Select(c => c.Name).OrderBy(n => n).ToArray());
    }

    [Fact]
    public void DuplicateAssignedKeysAreRejectedBeforeAnyChanges()
    {
        Seed("keep", "other");
        var parent = db.Set<Parent>().Include(p => p.Items).Single();
        var item = parent.Items.First();
        var desired = new[] { item with { Name = "edited" }, item };
        var collection = db.Entry(parent).Collection(p => p.Items);
        Assert.Throws<ArgumentException>(() => collection.ReplaceChildren(desired));
        Assert.Equal(0, db.SaveChanges());
        Assert.Equal(2, parent.Items.Count);
    }

    [Fact]
    public void CompositeKeysUseEveryPartAndTheConfiguredKeyComparer()
    {
        var parent = new Parent
        {
            Lines = new() { new("A", 1, "old"), new("A", 2, "remove"), new("B", 1, "keep") }
        };
        db.Add(parent);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var tracked = db.Set<Parent>().Include(p => p.Lines).Single();
        var desired = new[] { new Line("a", 1, "edited"), new Line("B", 1, "keep"), new Line("B", 2, "new") };
        db.Entry(tracked).Collection(p => p.Lines).ReplaceChildren(desired);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var lines = db.Set<Line>().ToList();
        Assert.Equal(3, lines.Count);
        Assert.Equal("edited", lines.Single(x => x.Code == "A" && x.Number == 1).Name);
        Assert.Equal("keep", lines.Single(x => x.Code == "B" && x.Number == 1).Name);
        Assert.Equal("new", lines.Single(x => x.Code == "B" && x.Number == 2).Name);
        Assert.All(lines, line => Assert.Equal(parent.Id, line.ParentId));
    }

    [Fact]
    public void AForeignParentIsRejectedBeforeUpdatingOrRemovingSiblings()
    {
        Seed("unchanged", "other");
        var tracked = db.Set<Parent>().Include(p => p.Items).Single();
        var desired = new[]
        {
            tracked.Items.First() with { Name = "edited" },
            new Child("wrong parent") { ParentId = tracked.Id + 1 }
        };

        var collection = db.Entry(tracked).Collection(p => p.Items);
        Assert.Throws<ArgumentException>(() => collection.ReplaceChildren(desired));
        Assert.Equal(0, db.SaveChanges());
        Assert.Equal(2, tracked.Items.Count);
    }

    [Fact]
    public void ExplicitEmptySnapshotDeletesRequiredOrphansOnly()
    {
        var parent = new Parent
        {
            Items = new List<Child> { new("keep") },
            Lines = new() { new("A", 1, "first"), new("A", 2, "second") }
        };
        db.Add(parent);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var tracked = db.Set<Parent>().Include(p => p.Lines).Single();
        db.Entry(tracked).Collection(p => p.Lines).ReplaceChildren(Array.Empty<Line>());
        db.SaveChanges();
        db.ChangeTracker.Clear();

        Assert.Empty(db.Set<Line>().ToList());
        Assert.Equal(parent.Id, db.Set<Child>().Single().ParentId);
    }

    [Fact]
    public void ASecondEditUsesTheEntryReturnedByTheFirstEdit()
    {
        var before = Seed();
        var entry = db.ApplyScalarChanges(before, before with { Name = "first" });
        db.ApplyScalarChanges(entry.Entity, entry.Entity with { Name = "second" });
        Assert.Equal("before", entry.OriginalValues[nameof(Parent.Name)]);
        Assert.Equal(1, db.SaveChanges());
        db.ChangeTracker.Clear();
        Assert.Equal("second", db.Set<Parent>().Single().Name);
    }

    private sealed record Parent
    {
        public int Id { get; init; }
        public string Name { get; init; } = "before";
        public int Version { get; init; } = 1;
        public ICollection<Child> Items { get; init; } = new List<Child>();
        public List<Line> Lines { get; init; } = new();
    }

    private sealed record Child(string Name)
    {
        public int Id { get; init; }
        public int? ParentId { get; init; }
    }

    private sealed record Line(string Code, int Number, string Name)
    {
        public int ParentId { get; init; }
    }

    private sealed class Records : DbContext
    {
        public Records(SqliteConnection sql)
            : base(new DbContextOptionsBuilder<Records>().UseSqlite(sql).Options) { }

        protected override void OnModelCreating(ModelBuilder model)
        {
            var parent = model.Entity<Parent>();
            parent.Property<string>("Note");
            parent.Property(p => p.Version).IsConcurrencyToken();
            parent.HasMany(p => p.Items).WithOne().HasForeignKey(c => c.ParentId);
            parent.HasMany(p => p.Lines).WithOne().HasForeignKey(l => l.ParentId);
            var line = model.Entity<Line>();
            line.HasKey(l => new { l.Code, l.Number });
            line.Property(l => l.Code).Metadata.SetValueComparer(
                new ValueComparer<string>(
                    (x, y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase),
                    x => StringComparer.OrdinalIgnoreCase.GetHashCode(x),
                    x => x));
        }
    }
}
