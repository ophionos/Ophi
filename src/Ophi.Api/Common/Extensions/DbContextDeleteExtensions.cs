using Microsoft.EntityFrameworkCore;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Common.Extensions;

public static class DbContextDeleteExtensions
{
    /// <summary>
    /// Deletes <paramref name="entity"/>, also when another request changed or removed the row after it
    /// was read. <paramref name="row"/> selects that same row.
    /// </summary>
    public static async Task DeleteAsync<T>(this OphiDbContext dbContext, T entity, IQueryable<T> row, CancellationToken cancellationToken)
        where T : class
    {
        dbContext.Remove(entity);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            await row.ExecuteDeleteAsync(cancellationToken);
        }
    }
}
