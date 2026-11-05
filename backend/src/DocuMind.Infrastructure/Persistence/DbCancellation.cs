using Microsoft.Data.SqlClient;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Recognises "the client went away while the database was working": a cancelled command surfaces as an
/// <see cref="OperationCanceledException"/> or, from SqlClient, as a <see cref="SqlException"/> with error number 0 ("Operation
/// cancelled by user"; every error the SERVER raises has a positive number), usually wrapped by EF Core in a DbUpdateException
/// or an InvalidOperationException. A deadlock, a timeout, a permission error or an outage is none of these and stays an error.
/// The caller must also know the request really was aborted: a client-side error with number 0 is only a cancellation then.
/// </summary>
public static class DbCancellation
{
    public static bool IsClientCancellation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return true;
            }

            if (current is SqlException sql && sql.Errors.Count > 0 && sql.Errors.Cast<SqlError>().All(e => e.Number == 0))
            {
                return true;
            }
        }

        return false;
    }
}
