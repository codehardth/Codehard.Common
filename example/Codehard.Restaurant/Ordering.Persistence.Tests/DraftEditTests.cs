using System.Data.Common;
using System.Text.RegularExpressions;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

public sealed partial class DraftEditTests : IDisposable
{
    private readonly Guid DraftId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly OrderLine A = Item(1), B = Item(2), C = Item(3), D = Item(4);
    private static OrderLine Item(int index) =>
        new(new Guid(index, 1, 0, new byte[8]), new Guid(index, 0, 0, new byte[8]), 1, index * 10m);

    private readonly DirectoryInfo? sqliteDirectory;
    private readonly DbContextOptions<DraftDb> concurrentOptions;
    private readonly DbContextOptions<DraftDb> options;
    private readonly List<(string Sql, Dictionary<string, object?> Values)> writes = [];

    private int saves;

    public DraftEditTests(ITestOutputHelper output)
    {
        var builder = new DbContextOptionsBuilder<DraftDb>();
        var provider = Environment.GetEnvironmentVariable("RESTAURANT_PROVIDER") ?? "SQLite";
        output.WriteLine($"Provider: {provider}");
        switch (provider)
        {
            case "SQLite":
                // Independent connections are required for simultaneous writers.
                sqliteDirectory = Directory.CreateTempSubdirectory();
                builder.UseSqlite(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(sqliteDirectory.FullName, "draft.db"), Pooling = false
                }.ToString());
                break;
#if RESTAURANT_SERVERS
            case "PostgreSQL":
                builder.UseNpgsql(ServerConnection());
                break;
            case "SqlServer":
                builder.UseSqlServer(ServerConnection());
                break;
#endif
            default:
                throw new InvalidOperationException("Unknown provider or missing -p:RestaurantServers=true.");
        }

        // Parallel commands do not share the sequential SQL recorder.
        concurrentOptions = builder.Options;
        var seeding = true;
        options = builder
            .LogTo((id, _) => id == RelationalEventId.CommandExecuted || id == CoreEventId.SaveChangesStarting, data =>
            {
                if (seeding) return;
                if (data.EventId == CoreEventId.SaveChangesStarting)
                {
                    saves++;
                    return;
                }
                var cmd = ((CommandExecutedEventData)data).Command;
                // SQL Server and Npgsql may batch DML. Retain parameters by name.
                foreach (var part in cmd.CommandText.Split(';', StringSplitOptions.TrimEntries))
                {
                    if (!Regex.IsMatch(part, @"^(UPDATE|INSERT INTO|DELETE FROM) ")) continue;
                    var values = cmd.Parameters.Cast<DbParameter>().ToDictionary(p => p.ParameterName, p => p.Value);
                    writes.Add((part.Replace('[', '"').Replace(']', '"'), values));
                    output.WriteLine($"{part} [{string.Join(", ", values.Select(p => $"{p.Key}={p.Value}"))}]");
                }
            }).Options;
        using var seed = new DraftDb(options);
        seed.Database.EnsureCreated();
        seed.Add(new DraftRow
        {
            Id = DraftId, Details = new() { Note = "no onions" },
            Lines = [.. new[] { A, B, C }.Select(x => new LineRow
                { OrderLineId = x.OrderLineId, MenuItemId = x.MenuItemId, Quantity = x.Quantity, UnitPrice = x.UnitPrice })]
        });
        seed.SaveChanges();
        seeding = false;
    }

#if RESTAURANT_SERVERS
    private static string ServerConnection() =>
        Environment.GetEnvironmentVariable("RESTAURANT_CONNECTION") ??
        throw new InvalidOperationException("Supply a connection to an isolated test database.");
#endif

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
        var before = edit.TrackedLines.ToDictionary(x => x.OrderLineId, x => x.Id);
        Assert.Equal(2, edit.Save(revised, 1));

        Assert.Equal(4, writes.Count);
        AssertVersionSql(1);
        var update = Assert.Single(writes, w => w.Sql.StartsWith("UPDATE \"Lines\""));
        Assert.Contains("SET \"Quantity\" =", update.Sql);
        Assert.Contains("WHERE \"Id\" =", update.Sql);
        Assert.Equal(before[B.OrderLineId], BoundValue(update, "Id"));
        Assert.Equal(updatedB.Quantity, BoundValue(update, "Quantity"));
        var delete = Assert.Single(writes, w => w.Sql.StartsWith("DELETE FROM \"Lines\""));
        Assert.Equal(before[C.OrderLineId], BoundValue(delete, "Id"));
        var insert = Assert.Single(writes, w => w.Sql.StartsWith("INSERT INTO \"Lines\""));
        Assert.Contains(D.OrderLineId, insert.Values.Values);

        var added = edit.TrackedLines.Single(x => x.OrderLineId == D.OrderLineId);
        Assert.True(added.Id > 0);
        Assert.Equal(DraftId, added.Draft.Id);
        Assert.Equal(new[] { A, B, C }, original.Lines.ToArray());
        Assert.Equal(new[] { A, updatedB, D }, revised.Lines.ToArray());

        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(new[] { A, updatedB, D }, reload.Original.Lines.ToArray());
        Assert.Equal(original.Note, reload.Original.Note);
        Assert.Equal(before[A.OrderLineId], reload.TrackedLines.Single(x => x.OrderLineId == A.OrderLineId).Id);
        Assert.Equal(added.Id, reload.TrackedLines.Single(x => x.OrderLineId == D.OrderLineId).Id);
    }

    [Fact]
    public void Unchanged_snapshot_issues_no_writes()
    {
        using var edit = new DraftEdit(options, DraftId);
        Assert.Equal(1, edit.Save(Revise(edit.Original, edit.Original.Lines), 1));
        Assert.Equal(0, saves);
        Assert.Empty(writes);
    }

    [Fact]
    public void Intentional_empty_replacement_clears_only_the_tracked_collection()
    {
        using var edit = new DraftEdit(options, DraftId);
        Assert.Equal(2, edit.Save(Revise(edit.Original, []), 1));
        using var reload = new DraftEdit(options, DraftId);
        Assert.Empty(reload.Original.Lines);
        Assert.Equal(3, edit.Original.Lines.Count);
    }

    [Fact]
    public void Duplicate_line_id_is_rejected_before_reconciliation()
    {
        using var edit = new DraftEdit(options, DraftId);
        var result = DraftCommands.ReplaceLines(edit, 1, [A, B with { OrderLineId = A.OrderLineId }], Now);
        Assert.IsType<BadRequest>(result.Result);
        Assert.Empty(writes);
        Assert.Equal(3, edit.TrackedLines.Count);
        Assert.Equal(1, edit.Save(edit.Original, 1));
    }

    [Fact]
    public void Second_writer_cannot_change_a_different_line_from_a_stale_snapshot()
    {
        using var first = new DraftEdit(options, DraftId);
        using var second = new DraftEdit(options, DraftId);
        var changed = A with { Quantity = 5 };
        Assert.Equal(first.OriginalVersion, second.OriginalVersion);
        Assert.Equal(2, first.Save(Revise(first.Original, [changed, B, C]), 1));
        AssertVersionSql(1);
        writes.Clear();
        var stale = Revise(second.Original, [A, B with { Quantity = 8 }, C]);
        var conflict = Assert.Throws<DbUpdateConcurrencyException>(() => second.Save(stale, 1));
        Assert.Contains(conflict.Entries, entry => entry.Entity is DraftRow);
        AssertVersionSql(1);
        Assert.Equal(2, saves);
        Assert.Throws<InvalidOperationException>(() => second.Save(stale, 1));
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(2, reload.OriginalVersion);
        Assert.Equal(new[] { changed, B, C }, reload.Original.Lines.ToArray());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public void Two_replacements_inserting_the_same_line_id_return_one_success_and_one_conflict(
        int secondQuantity, bool multipleInserts)
    {
        // Both edits read version 1 before either commits. No timing assumptions.
        using var first = new DraftEdit(options, DraftId);
        using var second = new DraftEdit(options, DraftId);
        Seq<OrderLine> winner = multipleInserts ? [A, B, C, D, Item(5), Item(6)] : [A, B, C, D];
        var duplicate = D with { Quantity = secondQuantity };
        Seq<OrderLine> loser = multipleInserts
            ? [A with { Quantity = 7 }, duplicate, Item(5), Item(7)]
            : [A, B, C, duplicate];

        var saved = DraftCommands.ReplaceLines(first, 1, winner, Now);
        Assert.Equal(2, Assert.IsType<Ok<long>>(saved.Result).Value);
        var result = DraftCommands.ReplaceLines(second, 1, loser, Now);
        Assert.Equal(409, Assert.IsType<Conflict>(result.Result).StatusCode);
        Assert.Equal(2, saves);
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(2, reload.OriginalVersion);
        Assert.Equal(winner.ToArray(), reload.Original.Lines.ToArray());
    }

    [Fact]
    public void Unique_violation_with_unchanged_version_remains_a_database_error()
    {
        using var edit = new DraftEdit(options, DraftId);
        // Simulate a writer that bypasses the root token. A duplicate alone cannot prove staleness.
        using (var other = new DraftDb(options))
        {
            other.Add(new LineRow { DraftId = DraftId, OrderLineId = D.OrderLineId, MenuItemId = D.MenuItemId,
                Quantity = D.Quantity, UnitPrice = D.UnitPrice });
            other.SaveChanges();
        }

        Assert.Throws<DbUpdateException>(() =>
            DraftCommands.ReplaceLines(edit, 1, [A, B, C, D with { Quantity = 9 }], Now));
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(1, reload.OriginalVersion);
        Assert.Equal(new[] { A, B, C, D }, reload.Original.Lines.ToArray());
    }

    [Theory]
    [InlineData("10.12345")]
    [InlineData("0.00001")]
    [InlineData("100000000000000")]
    public void Invalid_price_rejects_the_whole_replacement_before_writing(string text)
    {
        using var edit = new DraftEdit(options, DraftId);
        var price = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var result = DraftCommands.ReplaceLines(edit, 1, [A with { Quantity = 5 }, D with { UnitPrice = price }], Now);
        Assert.Equal(400, Assert.IsType<BadRequest>(result.Result).StatusCode);
        Assert.Equal(0, saves);
        Assert.Empty(writes);
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(1, reload.OriginalVersion);
        Assert.Equal(new[] { A, B, C }, reload.Original.Lines.ToArray());
    }

    [Fact]
    public void Exact_prices_round_trip_and_replay_does_not_increment_the_version()
    {
        Seq<OrderLine> lines = [A with { UnitPrice = 0m }, B with { UnitPrice = 10.12340m },
            C with { UnitPrice = 99_999_999_999_999.9999m }, D with { UnitPrice = 0.0001m }];
        using var first = new DraftEdit(options, DraftId);
        var saved = DraftCommands.ReplaceLines(first, 1, lines, Now);
        Assert.Equal(2, Assert.IsType<Ok<long>>(saved.Result).Value);
        writes.Clear();
        using var replay = new DraftEdit(options, DraftId);
        Assert.Equal(lines.ToArray(), replay.Original.Lines.ToArray());
        var unchanged = DraftCommands.ReplaceLines(replay, 2, lines, Now);
        Assert.Equal(2, Assert.IsType<Ok<long>>(unchanged.Result).Value);
        Assert.Equal(1, saves);
        Assert.Empty(writes);
    }

    private void AssertVersionSql(int oldVersion)
    {
        var root = Assert.Single(writes, w => w.Sql.StartsWith("UPDATE \"Drafts\""));
        var parts = root.Sql.Split("WHERE");
        Assert.Equal(2, parts.Length);
        Assert.Equal(oldVersion + 1, BoundValue((parts[0], root.Values), "Version"));
        Assert.Equal(oldVersion, BoundValue((parts[1], root.Values), "Version"));
    }

    private static Order WithNote(Order draft, string note) =>
        Order.CreateDraft(draft.Id, draft.Lines, LanguageExt.Prelude.Some(note)).Match(
            Succ: value => value, Fail: errors => throw new InvalidOperationException(errors.ToString()));

    [Fact]
    public void Owned_note_and_lines_share_one_version_and_roll_back_together()
    {
        using var winner = new DraftEdit(options, DraftId);
        using var loser = new DraftEdit(options, DraftId);
        Assert.Equal(2, winner.Save(WithNote(winner.Original, "new note"), 1));
        AssertVersionSql(1);
        Assert.DoesNotContain(writes, w => w.Sql.Contains("\"Lines\""));
        var rejected = WithNote(Revise(loser.Original, [A, D]), "stale note");
        Assert.Throws<DbUpdateConcurrencyException>(() => loser.Save(rejected, 1));

        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(2, reload.OriginalVersion);
        Assert.Equal(LanguageExt.Prelude.Some("new note"), reload.Original.Note);
        Assert.Equal(new[] { A, B, C }, reload.Original.Lines.ToArray());
        writes.Clear();
        Assert.Equal(3, reload.Save(WithNote(Revise(reload.Original, [A, D]), "both"), 2));
        AssertVersionSql(2);
        Assert.Equal(3, saves);
        using var final = new DraftEdit(options, DraftId);
        Assert.Equal(3, final.OriginalVersion);
        Assert.Equal(LanguageExt.Prelude.Some("both"), final.Original.Note);
        Assert.Equal(new[] { A, D }, final.Original.Lines.ToArray());
    }

    [Fact]
    public void Stale_client_version_is_rejected_before_reconciliation()
    {
        using var edit = new DraftEdit(options, DraftId);
        Assert.Throws<DbUpdateConcurrencyException>(() => edit.Save(Revise(edit.Original, []), 0));
        Assert.Equal(3, edit.TrackedLines.Count);
        Assert.Empty(writes);
        Assert.Equal(0, saves);
    }

    [Fact]
    public void Filtered_include_marked_loaded_cannot_supply_a_replacement_graph()
    {
        using var db = new DraftDb(options);
        var partial = db.Set<DraftRow>().Include(x => x.LinesNavigation.Where(l => l.Quantity > 1))
            .Single(x => x.Id == DraftId);
        Assert.True(db.Entry(partial).Collection(x => x.LinesNavigation).IsLoaded);
        Assert.Empty(partial.Lines);
        Assert.Throws<InvalidOperationException>(() => db.LoadForEdit(DraftId));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(writes);
    }

    [Fact]
    public void Mismatched_foreign_key_rejects_the_entire_replacement_before_mutation()
    {
        using var db = new DraftDb(options);
        var row = db.LoadForEdit(DraftId);
        var original = row.Snapshot();
        var desired = row.Lines.Select(x => new LineRow
        {
            Id = x.Id, DraftId = DraftId, OrderLineId = x.OrderLineId, MenuItemId = x.MenuItemId,
            Quantity = 9, UnitPrice = x.UnitPrice
        }).ToArray();
        desired[^1].DraftId = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() =>
            db.Entry(row).Collection(x => x.LinesNavigation).ReplaceChildren(desired));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(original, row.Snapshot());
        Assert.Empty(writes);
    }

    [Fact]
    public void Http_adapter_handles_validation_and_both_kinds_of_conflict()
    {
        using var stale = new DraftEdit(options, DraftId);
        using var current = new DraftEdit(options, DraftId);
        Assert.Equal(400, Assert.IsType<BadRequest>(DraftCommands.ReplaceLines(
            current, 1, [A with { Quantity = 0 }], Now).Result).StatusCode);
        Assert.IsType<BadRequest>(DraftCommands.ReplaceLines(current, 1, [A, A], Now).Result);
        Assert.Equal(409, Assert.IsType<Conflict>(DraftCommands.ReplaceLines(current, 0, [], Now).Result).StatusCode);
        Assert.Equal(0, saves);
        Assert.Empty(writes);

        var saved = DraftCommands.ReplaceLines(current, 1, [A, C], Now);
        Assert.Equal(2, Assert.IsType<Ok<long>>(saved.Result).Value);
        var conflict = DraftCommands.ReplaceLines(stale, 1, [A, B], Now);
        Assert.Equal(409, Assert.IsType<Conflict>(conflict.Result).StatusCode);
        Assert.Equal(2, saves);
        using var reload = new DraftEdit(options, DraftId);
        Assert.Equal(new[] { A, C }, reload.Original.Lines.ToArray());
    }

    [Fact]
    public void A_no_op_cannot_report_an_obsolete_version_as_current()
    {
        using var stale = new DraftEdit(options, DraftId);
        using var winner = new DraftEdit(options, DraftId);
        Assert.Equal(2, winner.Save(Revise(winner.Original, [B]), 1));
        writes.Clear();
        Assert.Throws<DbUpdateConcurrencyException>(() => stale.Save(stale.Original, 1));
        Assert.Empty(writes);
        Assert.Equal(1, saves);
    }

    public void Dispose() => sqliteDirectory?.Delete(recursive: true);
}
