using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Recognises "someone else got there first": an optimistic-concurrency loss, a unique-index violation or a deadlock victim.
/// These are normal outcomes of two requests racing, so the API answers 409 (try again), not 500.
/// </summary>
public static class DbConflict
{
    private const int DeadlockVictim = 1205;
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

    /// <summary>What kind of race this was, for the log: the exception type and the SQL Server error number. Never the message: a unique-key message contains the clear key value (an email).</summary>
    public static string Describe(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return $"SqlException error {sql.Number}";
            }

            if (current is DbUpdateConcurrencyException)
            {
                return nameof(DbUpdateConcurrencyException);
            }
        }

        return exception.GetType().Name;
    }

    public static bool IsConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateConcurrencyException)
            {
                return true;
            }

            if (current is SqlException sql &&
                sql.Errors.Cast<SqlError>().Any(e => e.Number is DeadlockVictim or UniqueIndexViolation or UniqueConstraintViolation))
            {
                return true;
            }
        }

        return false;
    }
}
