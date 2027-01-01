using System.Data.Common;
using System.Text.RegularExpressions;
using LanguageExt;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

public sealed class DraftEditTests : IDisposable
{
    private static readonly Guid DraftId = Guid.Parse("01234567-0000-0000-0000-000000000000");
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly OrderLine A = Item(1), B = Item(2), C = Item(3), D = Item(4);
    private static OrderLine Item(int index) => new(new Guid(index, 0, 0, new byte[8]), 1, index * 10m);

    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly DbContextOptions<DraftDb> options;
    private readonly List<(string Sql, Dictionary<string, object?> Values)> writes = [];

    public DraftEditTests(ITestOutputHelper output)
    {
        connection.Open();
        options = new DbContextOptionsBuilder<DraftDb>().UseSqlite(connection)
            .LogTo((id, _) => id == RelationalEventId.CommandExecuted, data =>
            {
                var cmd = ((CommandExecutedEventData)data).Command;
                if (cmd.CommandText.StartsWith("SELECT", StringComparison.Ordinal)) return;
                writes.Add((cmd.CommandText, cmd.Parameters.Cast<DbParameter>().ToDictionary(p => p.ParameterName, p => p.Value)));
            }).Options;
        using var seed = new DraftDb(options);
        seed.Database.EnsureCreated();
        seed.Add(new DraftRow
        {
            Id = DraftId, Note = "no onions",
            Lines = [.. new[] { A, B, C }.Select(x => new LineRow
                { MenuItemId = x.MenuItemId, Quantity = x.Quantity, UnitPrice = x.UnitPrice })]
        });
        seed.SaveChanges();
        writes.Clear();
        this.output = output;
    }

    private readonly ITestOutputHelper output;

    private static Order Revise(Order draft, Seq<OrderLine> items) => draft.ReviseLines(items, Now).Match(
        Succ: change => change.State, Fail: error => throw new InvalidOperationException(error.Message));

    // SQLite may enumerate parameters in a different order from their SQL placeholders.
    private static int BoundValue((string Sql, Dictionary<string, object?> Values) write, string column)
    {
        var match = Regex.Match(write.Sql, $@"""{column}""\s*=\s*(@\w+)");
        Assert.True(match.Success, write.Sql);
        return Convert.ToInt32(write.Values[match.Groups[1].Value]);
    }

    [Fact]
    public void Snapshot_survives_fixup_generated_keys_and_reloading()
    {
        var updatedB = B with { Quantity = 7 };
        using var edit = new DraftEdit(options, DraftId);
        var original = edit.Original;
        var revised = Revise(original, [A, updatedB, D]);
        var before = edit.TrackedLines.ToDictionary(x => x.MenuItemId, x => x.Id);
        Assert.Equal(3, edit.SaveLines(revised));
        foreach (var write in writes)
            output.WriteLine($"{write.Sql.Trim()}  [{string.Join(", ", write.Values.Select(p => $"{p.Key}={p.Value}"))}]");

        Assert.Equal(3, writes.Count);
        var update = Assert.Single(writes, w => w.Sql.StartsWith("UPDATE \"Lines\""));
        Assert.Contains("SET \"Quantity\" =", update.Sql);
        Assert.Contains("WHERE \"Id\" =", update.Sql);
        Assert.Equal(before[B.MenuItemId], BoundValue(update, "Id"));
        Assert.Equal(updatedB.Quantity, BoundValue(update, "Quantity"));
        var delete = Assert.Single(writes, w => w.Sql.StartsWith("DELETE FROM \"Lines\""));
        Assert.Equal(before[C.MenuItemId], BoundValue(delete, "Id"));
        var insert = Assert.Single(writes, w => w.Sql.StartsWith("INSERT INTO \"Lines\""));
        Assert.Contains(D.MenuItemId, insert.Values.Values);

        var added = edit.TrackedLines.Single(x => x.MenuItemId == D.MenuItemId);
        Assert.True(added.Id > 0);
        Assert.Equal(DraftId, added.Draft.Id);
        Assert.Equal(new[] { A, B, C }, original.Lines.ToArray());
        Assert.Equal(new[] { A, updatedB, D }, revised.Lines.ToArray());

        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(new[] { A, updatedB, D }, reload.Original.Lines.ToArray());
        Assert.Equal(original.Note, reload.Original.Note);
        Assert.Equal(before[A.MenuItemId], reload.TrackedLines.Single(x => x.MenuItemId == A.MenuItemId).Id);
        Assert.Equal(added.Id, reload.TrackedLines.Single(x => x.MenuItemId == D.MenuItemId).Id);
    }

    [Fact]
    public void Unchanged_snapshot_issues_no_writes()
    {
        using var edit = new DraftEdit(options, DraftId);
        Assert.Equal(0, edit.SaveLines(Revise(edit.Original, edit.Original.Lines)));
        Assert.Empty(writes);
    }

    [Fact]
    public void Intentional_empty_replacement_clears_only_the_tracked_collection()
    {
        using var edit = new DraftEdit(options, DraftId);
        Assert.Equal(3, edit.SaveLines(Revise(edit.Original, [])));
        using var reload = new DraftEdit(options, DraftId);
        Assert.Empty(reload.Original.Lines);
        Assert.Equal(3, edit.Original.Lines.Count);
    }

    [Fact]
    public void Duplicate_menu_key_is_rejected_before_reconciliation()
    {
        using var edit = new DraftEdit(options, DraftId);
        var duplicate = Revise(edit.Original, [A, A]);
        Assert.Throws<ArgumentException>(() => edit.SaveLines(duplicate));
        Assert.Empty(writes);
        Assert.Equal(3, edit.TrackedLines.Count);
        Assert.Equal(0, edit.SaveLines(edit.Original));
    }

    public void Dispose() => connection.Dispose();
}
