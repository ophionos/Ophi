using System.Data.Common;

namespace Ophi.Infrastructure.Persistence;

/// <summary>Tells an unavailable database from one that refused the data.</summary>
public static class DatabaseOutage
{
    public static bool Is(Exception exception)
    {
        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            // Without a SqlState the server never answered; class 08 is the connection, 57P a shutdown.
            if (e is DbException db)
                return db.IsTransient || string.IsNullOrEmpty(db.SqlState)
                    || db.SqlState.StartsWith("08", StringComparison.Ordinal)
                    || db.SqlState.StartsWith("57P", StringComparison.Ordinal);
        }

        return false;
    }
}
