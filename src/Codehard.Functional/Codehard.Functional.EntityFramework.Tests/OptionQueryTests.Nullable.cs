using System.Linq.Expressions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

namespace Codehard.Functional.EntityFramework.Tests;

public partial class OptionQueryTests
{
    [Fact]
    public void ToNullableBindsToTheExpectedExtensions()
    {
        Expression<Func<Option<int>, int?>> number = x => x.ToNullable();
        Expression<Func<Option<string>, string?>> text = x => x.ToNullable();
        Assert.Equal(typeof(OptionExtensions), ((MethodCallExpression)number.Body).Method.DeclaringType);
        Assert.Equal(typeof(OptionReferenceExtensions), ((MethodCallExpression)text.Body).Method.DeclaringType);
        Assert.Null(Option<string>.None.ToNullable());
        Assert.Equal("", Option.Some("").ToNullable());
        var instance = new object();
        Assert.Same(instance, Option.Some(instance).ToNullable());
        Assert.Null(Option<object>.None.ToNullable());
    }

    private static class ApplicationMethods
    {
        public static string? ToNullable(Option<string> value) => "custom";
    }

    [Fact]
    public void UnrelatedToNullableIsNotRewritten()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Rows.Where(x => ApplicationMethods.ToNullable(x.Name) == "custom").ToQueryString());
        Assert.All(Rows.Select(x => ApplicationMethods.ToNullable(x.Name)).ToArray(),
            result => Assert.Equal("custom", result));
    }

    private void AddSecondMissingName()
    {
        db.Add(new Sample(4, null, null, null, null));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task NullableNamesGroupInSqlAndPreserveEmptyStrings()
    {
        AddSecondMissingName();
        var names = Rows.OrderBy(x => x.Id).Select(x => x.Name.ToNullable());
        Assert.Equal(new string?[] { null, "", "ABC", null }, await names.ToArrayAsync());
        Assert.Equal(2, await Rows.CountAsync(x => x.Name.ToNullable() == null));
        Assert.Equal(2, (await Rows.SingleAsync(x => x.Name.ToNullable() == "")).Id);
        var groups = Rows.GroupBy(x => x.Name.ToNullable()).Select(g => new { g.Key, Count = g.Count() });
        Assert.Contains("GROUP BY", groups.ToQueryString());
        var counts = await groups.ToListAsync();
        Assert.Equal(3, counts.Count);
        Assert.Equal(2, counts.Single(g => g.Key == null).Count);
        Assert.Equal(1, counts.Single(g => g.Key == "").Count);
        Assert.Equal(1, counts.Single(g => g.Key == "ABC").Count);
    }

    [Fact]
    public async Task NullableNameJoinsMatchNativeNullableKeys()
    {
        AddSecondMissingName();
        var simple = from a in Rows
                     join b in Rows on a.Name.ToNullable() equals b.Name.ToNullable()
                     orderby a.Id, b.Id
                     select new { A = a.Id, B = b.Id };
        var native = from a in Rows
                     join b in Rows on EF.Property<string?>(a, "name") equals EF.Property<string?>(b, "name")
                     orderby a.Id, b.Id
                     select new { A = a.Id, B = b.Id };
        Assert.Contains("INNER JOIN", simple.ToQueryString());
        var pairs = await simple.ToListAsync();
        Assert.Equal(await native.ToListAsync(), pairs);
        Assert.Equal(new[] { new { A = 2, B = 2 }, new { A = 3, B = 3 } }, pairs);

        // Both missing names have the same second key. Let EF determine null
        // compensation for the composite key on the current provider.
        var composite = from a in Rows
                        join b in Rows on new { Name = a.Name.ToNullable(), K = a.Id % 3 }
                            equals new { Name = b.Name.ToNullable(), K = b.Id % 3 }
                        orderby a.Id, b.Id
                        select new { A = a.Id, B = b.Id };
        var nativeComposite = from a in Rows
                              join b in Rows on new { Name = EF.Property<string?>(a, "name"), K = a.Id % 3 }
                                  equals new { Name = EF.Property<string?>(b, "name"), K = b.Id % 3 }
                              orderby a.Id, b.Id
                              select new { A = a.Id, B = b.Id };
        Assert.Equal(await nativeComposite.ToListAsync(), await composite.ToListAsync());
    }

    [Fact]
    public async Task NullableNameAggregatesUseServerMinAndMax()
    {
        var native = Rows.Select(x => EF.Property<string?>(x, "name"));
        var min = native.Min();
        var max = native.Max();
        db.Commands.Clear();
        Assert.Equal(min, Rows.Min(x => x.Name.ToNullable()));
        Assert.Equal(max, Rows.Max(x => x.Name.ToNullable()));
        Assert.Equal(min, await Rows.MinAsync(x => x.Name.ToNullable()));
        Assert.Equal(max, await Rows.MaxAsync(x => x.Name.ToNullable()));
        Assert.Equal(2, db.Commands.Count(sql => sql.Contains("MIN(", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(2, db.Commands.Count(sql => sql.Contains("MAX(", StringComparison.OrdinalIgnoreCase)));
        foreach (var subset in new[] { Rows.Where(x => x.Id == 1), Rows.Where(x => x.Id < 0) })
        {
            Assert.Null(await subset.MinAsync(x => x.Name.ToNullable()));
            Assert.Null(await subset.MaxAsync(x => x.Name.ToNullable()));
        }
    }

    [Fact]
    public async Task ExecuteUpdateWritesDefaultsAndNullsInOneCommand()
    {
        var target = Rows.Where(x => x.Id == 3);
        db.Commands.Clear();
        Assert.Equal(1, target.ExecuteUpdate(u => u
            .SetProperty(x => x.Score.ToNullable(), 0)
            .SetProperty(x => x.Name.ToNullable(), "")));
        Assert.Contains("UPDATE", Assert.Single(db.Commands));
        var row = await target.AsNoTracking().SingleAsync();
        Assert.Equal(Option.Some(0), row.Score);
        Assert.Equal(Option.Some(""), row.Name);

        db.Commands.Clear();
        Assert.Equal(1, await target.ExecuteUpdateAsync(u => u
            .SetProperty(x => x.Score.ToNullable(), (int?)null)
            .SetProperty(x => x.Name.ToNullable(), (string?)null)));
        Assert.Contains("UPDATE", Assert.Single(db.Commands));
        row = await target.AsNoTracking().SingleAsync();
        Assert.True(row.Score.IsNone);
        Assert.True(row.Name.IsNone);
        Assert.Equal(2, (await Rows.SingleAsync(x => x.Name == "")).Id);
        Assert.Equal(1, await target.ExecuteUpdateAsync(u => u.SetProperty(x => x.Name.ToNullable(), "new")));
        Assert.Equal(Option.Some("new"), (await target.AsNoTracking().SingleAsync()).Name);
    }

    [Fact]
    public async Task ExecuteUpdateUsesExistingValuesAndRollsBack()
    {
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync("before_update");
        var delta = 5;
        var suffix = "!";
        var present = Rows.Where(x => x.Name.ToNullable() != null);
        db.Commands.Clear();
        Assert.Equal(2, await present.ExecuteUpdateAsync(u => u
            .SetProperty(x => x.Score.ToNullable(), x => x.Score.ToNullable() + delta)
            .SetProperty(x => x.Name.ToNullable(), x => x.Name.ToNullable() + suffix)));
        Assert.Contains("UPDATE", Assert.Single(db.Commands));
        var rows = await Rows.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(new int?[] { null, 5, 47 }, rows.Select(x => x.Score.ToNullable()));
        Assert.Equal(new string?[] { null, "!", "ABC!" }, rows.Select(x => x.Name.ToNullable()));

        await transaction.RollbackToSavepointAsync("before_update");
        var original = await Rows.AsNoTracking().SingleAsync(x => x.Id == 3);
        Assert.Equal(Option.Some(42), original.Score);
        Assert.Equal(Option.Some("ABC"), original.Name);
    }

    [Fact]
    public void ExecuteUpdateSupportsConvertedEnumsAndInheritedFields()
    {
        db.Add(new Player(10, null));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        Assert.Equal(1, db.Set<Player>().ExecuteUpdate(u => u.SetProperty(x => x.Rank.ToNullable(), 0)));
        Assert.Equal(0, db.Set<Ranked>().OfType<Player>().Single().Rank.ToNullable());
        var target = Rows.Where(x => x.Id == 1);
        Assert.Equal(1, target.ExecuteUpdate(u => u.SetProperty(x => x.State.ToNullable(), Status.Active)));
        Assert.Equal(Status.Active, target.AsNoTracking().Single().State.ToNullable());
        Assert.Equal(1, target.ExecuteUpdate(u => u.SetProperty(x => x.State.ToNullable(), (Status?)null)));
        Assert.True(target.AsNoTracking().Single().State.IsNone);
    }

    [Fact]
    public void DirectOptionSetterIsNotAMappedProperty()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Rows.ExecuteUpdate(u => u.SetProperty(x => x.Score, Option.Some(0))));
    }

    [Fact]
    public void NullableReferencesResolveInheritedFieldsAcrossMappingStrategies()
    {
        Verify<TptEntry>();
        Verify<TpcEntry>();

        void Verify<T>() where T : Named<T>, new()
        {
            db.AddRange(new T { Id = 1 }, new T { Id = 2, Label = "" });
            db.SaveChanges();
            db.ChangeTracker.Clear();
            Assert.Equal(1, db.Set<T>().Single(x => x.Label.ToNullable() == null).Id);
            Assert.Equal(2, db.Set<Named<T>>().OfType<T>().Single(x => x.Label.ToNullable() == "").Id);
        }
    }

    private enum Status { Inactive, Active }

    private abstract class Named<T>
    {
        private string? label;
        public int Id { get; set; }
        public Option<string> Label
        {
            get => Prelude.Optional(label);
            init => label = value.ToNullable();
        }
    }

    private sealed class TptEntry : Named<TptEntry> { }
    private sealed class TpcEntry : Named<TpcEntry> { }
}
