using Codehard.Functional.EntityFramework;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

// Store drafts only. EF can mutate these rows without touching an Order or OrderLine.
internal sealed class DraftRow
{
    public Guid Id { get; set; }
    public long Version { get; set; } = 1;
    public DraftDetails Details { get; set; } = new();
    public Seq<LineRow> Lines { get; set; } = Seq<LineRow>();
    internal ICollection<LineRow> LinesNavigation =>
        new SeqNavigation<LineRow>(() => Lines, value => Lines = value);

    public Order Snapshot()
    {
        // Materialize now. A lazy projection could observe subsequent EF mutations.
        OrderLine[] items = Lines.OrderBy(x => x.MenuItemId)
            .Select(x => new OrderLine(x.MenuItemId, x.Quantity, x.UnitPrice)).ToArray();
        return Order.CreateDraft(Id, [.. items], Optional(Details.Note)).Match(
            Fail: errors => throw new InvalidOperationException(errors.ToString()),
            Succ: order => order);
    }
}

internal sealed class DraftDetails
{
    public string? Note { get; set; }
}

internal sealed class LineRow
{
    public int Id { get; set; }
    public Guid DraftId { get; set; }
    public DraftRow Draft { get; set; } = null!;
    public Guid MenuItemId { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

internal sealed class DraftDb(DbContextOptions<DraftDb> options) : DbContext(options)
{
    private const string MenuItemIndex = "IX_Lines_DraftId_MenuItemId";

    public DraftRow LoadForEdit(Guid id)
    {
        // Filtered Include also sets IsLoaded. Only trust this query on a clean tracker.
        if (ChangeTracker.Entries().Any())
            throw new InvalidOperationException("A draft edit requires a fresh context.");

        return Set<DraftRow>().AsTracking().AsSingleQuery().IncludeSeq(x => x.Lines)
            .Single(x => x.Id == id);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        var drafts = model.Entity<DraftRow>().ToTable("Drafts");
        drafts.Property(x => x.Id).ValueGeneratedNever();
        drafts.Property(x => x.Version).IsConcurrencyToken().ValueGeneratedNever();
        drafts.OwnsOne(x => x.Details, owned => owned.ToTable("DraftDetails"));
        model.Entity<LineRow>().Property(x => x.UnitPrice).HasPrecision(18, 4);
        drafts.HasManySeq(x => x.Lines).WithOne(x => x.Draft).HasForeignKey(x => x.DraftId)
            .OnDelete(DeleteBehavior.Cascade);
        model.Entity<LineRow>().ToTable("Lines").HasIndex(x => new { x.DraftId, x.MenuItemId })
            .IsUnique().HasDatabaseName(MenuItemIndex);
    }

    // A server batch may report the duplicate INSERT before EF observes the failed root UPDATE.
    // SQLite executes these statements separately and EF detects the stale root directly.
    public static bool IsMenuItemCollision(DbUpdateException error) => error.InnerException switch
    {
#if RESTAURANT_SERVERS
        Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation,
            TableName: "Lines", ConstraintName: MenuItemIndex } => true,
        Microsoft.Data.SqlClient.SqlException sql => sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>()
            .Any(e => e.Number == 2601 && e.Message.Contains($"'{MenuItemIndex}'", StringComparison.Ordinal)),
#endif
        _ => false
    };
}

// Own the unfiltered load in a fresh context. Do not accept caller-provided tracked graphs:
// a filtered Include can mark an incomplete collection as loaded.
internal sealed class DraftEdit : IDisposable
{
    private readonly DbContextOptions<DraftDb> options;
    private readonly DraftDb db;
    private readonly DraftRow row;
    private bool consumed;
    public long OriginalVersion { get; }
    public Order Original { get; }
    internal Seq<LineRow> TrackedLines => row.Lines;

    public DraftEdit(DbContextOptions<DraftDb> options, Guid id)
    {
        this.options = options;
        db = new DraftDb(options);
        try
        {
            row = db.LoadForEdit(id);
            OriginalVersion = row.Version;
            Original = row.Snapshot();
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public long Save(Order revised, long expectedVersion)
    {
        if (consumed)
            throw new InvalidOperationException("Reload before another edit.");
        if (expectedVersion != OriginalVersion)
            throw new DbUpdateConcurrencyException("The caller supplied a stale draft version.");
        if (revised.Id != row.Id || revised.Status != OrderStatus.Draft)
            throw new ArgumentException("Expected a draft for the loaded order.", nameof(revised));

        // Draft fixture: one line per menu item. Only the tracked graph supplies database IDs.
        var ids = row.Lines.ToDictionary(x => x.MenuItemId, x => x.Id);
        var desired = revised.Lines.ToDictionary(x => x.MenuItemId).Values.Select(item => new LineRow
        {
            Id = ids.GetValueOrDefault(item.MenuItemId),
            DraftId = row.Id,
            MenuItemId = item.MenuItemId,
            Quantity = item.Quantity,
            UnitPrice = item.UnitPrice
        }).ToArray();
        // A failed SaveChanges leaves pending entries. Never retry this graph.
        consumed = true;
        db.Entry(row).Collection(x => x.LinesNavigation).ReplaceChildren(desired);
        row.Details.Note = revised.Note.Match(Some: value => value, None: () => (string?)null);
        if (!db.ChangeTracker.HasChanges())
        {
            // With no UPDATE, EF cannot check the token. Re-read just the version.
            if (!db.Set<DraftRow>().Any(x => x.Id == row.Id && x.Version == expectedVersion))
                throw new DbUpdateConcurrencyException("The unchanged draft is stale.");
            return OriginalVersion;
        }

        // EF keeps the original token for WHERE. The default relational transaction
        // includes the root, owned details and every line in this single save.
        row.Version = checked(OriginalVersion + 1);
        try
        {
            db.SaveChanges();
        }
        catch (DbUpdateException error) when (DraftDb.IsMenuItemCollision(error))
        {
            // SaveChanges has rolled back. Verify the token independently of the failed graph.
            using var check = new DraftDb(options);
            if (check.Set<DraftRow>().Any(x => x.Id == row.Id && x.Version == expectedVersion))
                throw;

            throw new DbUpdateConcurrencyException("The draft changed while adding a menu item.", error);
        }
        return row.Version;
    }

    public void Dispose() => db.Dispose();
}
