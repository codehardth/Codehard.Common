using Codehard.Functional.EntityFramework;
using Codehard.Infrastructure.EntityFramework.Extensions;
using LanguageExt;
using Microsoft.EntityFrameworkCore;
using static LanguageExt.Prelude;

namespace Codehard.Restaurant.Ordering.Persistence.Tests;

// B1 stores drafts only. EF can mutate these rows without touching an Order or OrderLine.
internal sealed class DraftRow
{
    public Guid Id { get; set; }
    public string? Note { get; set; }
    public Seq<LineRow> Lines { get; set; } = Seq<LineRow>();
    internal ICollection<LineRow> LinesNavigation =>
        new SeqNavigation<LineRow>(() => Lines, value => Lines = value);

    public Order Snapshot()
    {
        // Materialize now. A lazy projection could observe subsequent EF mutations.
        OrderLine[] items = Lines.OrderBy(x => x.MenuItemId)
            .Select(x => new OrderLine(x.MenuItemId, x.Quantity, x.UnitPrice)).ToArray();
        return Order.CreateDraft(Id, [.. items], Optional(Note)).Match(
            Fail: errors => throw new InvalidOperationException(errors.ToString()),
            Succ: order => order);
    }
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
    protected override void OnModelCreating(ModelBuilder model)
    {
        var drafts = model.Entity<DraftRow>().ToTable("Drafts");
        drafts.Property(x => x.Id).ValueGeneratedNever();
        drafts.HasManySeq(x => x.Lines).WithOne(x => x.Draft).HasForeignKey(x => x.DraftId)
            .OnDelete(DeleteBehavior.Cascade);
        model.Entity<LineRow>().ToTable("Lines").HasIndex(x => new { x.DraftId, x.MenuItemId }).IsUnique();
    }
}

// Own the unfiltered load in a fresh context. Do not accept caller-provided tracked graphs:
// a filtered Include can mark an incomplete collection as loaded.
internal sealed class DraftEdit : IDisposable
{
    private readonly DraftDb db;
    private readonly DraftRow row;
    public Order Original { get; }
    internal Seq<LineRow> TrackedLines => row.Lines;

    public DraftEdit(DbContextOptions<DraftDb> options, Guid id)
    {
        db = new DraftDb(options);
        try
        {
            row = db.Set<DraftRow>().IncludeSeq(x => x.Lines).Single(x => x.Id == id);
            Original = row.Snapshot();
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public int SaveLines(Order revised)
    {
        if (revised.Id != row.Id || revised.Status != OrderStatus.Draft)
            throw new ArgumentException("Expected a draft for the loaded order.", nameof(revised));

        // B1 fixture: one line per menu item. Only the tracked graph supplies database IDs.
        var ids = row.Lines.ToDictionary(x => x.MenuItemId, x => x.Id);
        var desired = revised.Lines.ToDictionary(x => x.MenuItemId).Values.Select(item => new LineRow
        {
            Id = ids.GetValueOrDefault(item.MenuItemId),
            DraftId = row.Id,
            MenuItemId = item.MenuItemId,
            Quantity = item.Quantity,
            UnitPrice = item.UnitPrice
        }).ToArray();
        db.Entry(row).Collection(x => x.LinesNavigation).ReplaceChildren(desired);
        return db.SaveChanges();
    }

    public void Dispose() => db.Dispose();
}
