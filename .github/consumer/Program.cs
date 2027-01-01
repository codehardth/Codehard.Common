using System.Net;
using Codehard.Functional.AspNetCore;
using Codehard.Functional.EntityFramework;
using Codehard.Functional.EntityFramework.Monads;
using LanguageExt;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShopDb = Codehard.Functional.EntityFramework.Monads.Db<Consumer.ShopContext>;

namespace Consumer;

public static class Program
{
    public static async Task Main()
    {
        await using var db = new ShopContext();
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        using var env = EnvIO.New();

        // Replaces the old generated context wrapper with an ordinary Db workflow.
        var order = new Order { Note = "draft", Lines = Prelude.Seq(new Line { Quantity = 3 }) };
        var insert =
            from entry in ShopDb.Add(order)
            from saved in ShopDb.Save()
            select entry.Entity.Id;
        var id = await insert.Run(db).RunAsync(env);
        db.ChangeTracker.Clear();
        var found = await ShopDb.Find<Order>(id).Run(db).RunAsync(env);
        Check(id > 0 && found.IsSome, "Add / Save / Find");

        var query = ShopDb.Query<Order>()
            .Where(o => o.Note.IsSome && o.Lines.Exists(l => l.Quantity > 1))
            .With(q => q.AsNoTracking().OrderBy(o => o.Id).Take(1))
            .Select(o => o.Id).ToListDb();
        var ids = await query.Run(db).RunAsync(env);
        Check(ids.Count == 1 && ids[0] == id, "Query / With / Option / Seq");

        var rows = await db.Set<Order>().Where(o => o.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Note.ToNullable(), (string?)null));
        db.ChangeTracker.Clear();
        var reloaded = await db.Set<Order>().AsNoTracking().SingleAsync(o => o.Id == id);
        Check(rows == 1 && reloaded.Note.IsNone, "Option ExecuteUpdate and reload");
        MigrationCheck.Run(db);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers();
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var response = await client.GetAsync(app.Urls.Single() + "/missing");
        Check(response.StatusCode == HttpStatusCode.NotFound, "Eff failure over HTTP");
        await app.StopAsync();
    }

    private static void Check(bool passed, string scenario)
    {
        if (!passed) throw new InvalidOperationException(scenario);
        Console.WriteLine($"PASS: {scenario}");
    }
}

public sealed class OrdersController : ControllerBase
{
    [HttpGet("/missing")]
    public async Task<IActionResult> Missing(CancellationToken ct)
    {
        var error = HttpResultError.New(HttpStatusCode.NotFound, "Order missing", "missing-order");
        var effect = Eff<int>.LiftIO(IO.fail<int>(error));
        return await effect.RunToResultAsync(cancellationToken: ct);
    }
}

public sealed class ShopContext : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseSqlite("Data Source=:memory:").AddOptionalTranslator().AddSeqTranslator();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Order>().HasOptionProperty(o => o.Note);
        model.Entity<Order>().HasManySeq(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
    }
}

public sealed class Order
{
    private string? note;
    private Seq<Line> lines = Seq<Line>.Empty;
    public int Id { get; set; }
    public Option<string> Note { get => Prelude.Optional(note); set => note = value.ToNullable(); }
    public Seq<Line> Lines { get => lines; init => lines = value; }
    private ICollection<Line> LinesNavigation => new SeqNavigation<Line>(() => lines, xs => lines = xs);
}

public sealed class Line
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int Quantity { get; set; }
}
