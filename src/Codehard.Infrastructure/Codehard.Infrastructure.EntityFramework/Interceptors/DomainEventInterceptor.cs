using Codehard.Common.DomainModel;
using Codehard.Infrastructure.EntityFramework.Processors;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Codehard.Infrastructure.EntityFramework.Interceptors;

public class DomainEventInterceptor<TEvent> : SaveChangesInterceptor
    where TEvent : IDomainEvent
{
    private readonly IDomainEventProcessor[] processors;

    public DomainEventInterceptor(params IDomainEventProcessor[] processors)
    {
        this.processors = processors;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        var context = eventData.Context;

        if (context is null)
        {
            return result;
        }

        var entries =
            context.ChangeTracker.Entries()
                   .Where(e => e.Entity is IEntity)
                   .Select(e => e.Entity as IEntity);

        var expectedEntries =
            entries.Where(e => e!.Events.Any(ev => ev.GetType() == typeof(TEvent)));

        if (!expectedEntries.Any())
        {
            return result;
        }

        using var ownedTransaction = context.Database.CurrentTransaction is null
            ? context.Database.BeginTransaction()
            : null;

        try
        {
            foreach (var processor in this.processors)
            {
                processor.Process(context, expectedEntries);
            }

            ownedTransaction?.Commit();
        }
        catch (Exception)
        {
            ownedTransaction?.Rollback();

            throw;
        }

        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;

        if (context is null)
        {
            return result;
        }

        var entries =
            context.ChangeTracker.Entries()
                   .Where(e => e.Entity is IEntity)
                   .Select(e => e.Entity as IEntity);

        var expectedEntries =
            entries.Where(e => e!.Events.Any(ev => ev.GetType() == typeof(TEvent)));

        if (!expectedEntries.Any())
        {
            return result;
        }

        await using var ownedTransaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            foreach (var processor in this.processors)
            {
                await processor.ProcessAsync(context, expectedEntries, cancellationToken);
            }

            if (ownedTransaction is not null)
                await ownedTransaction.CommitAsync(cancellationToken);
        }
        catch (Exception)
        {
            if (ownedTransaction is not null)
                await ownedTransaction.RollbackAsync(CancellationToken.None);

            throw;
        }

        return result;
    }
}