using Microsoft.Data.SqlClient;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Recognises "the client went away while the database was working". SqlClient reports a cancelled command in several shapes,
/// all found by probing real aborts: an <see cref="OperationCanceledException"/>; a <see cref="SqlException"/> whose errors are
/// all client-side cancellation errors (number 0, class below 20: "A severe error occurred on the current command ... Operation
/// cancelled by user") or error 3980 that the SERVER raises when the batch is aborted by the client's attention signal; and a
/// bare <see cref="InvalidOperationException"/> with SqlClient's "Operation cancelled by user" text, thrown from some read paths.
/// EF Core wraps these in a DbUpdateException or an InvalidOperationException ("likely due to a transient failure"), so the chain
/// is searched. A deadlock, a timeout, an unreachable server, a killed session (error 596, class 21) or an outage is none of these
/// and stays an error. The caller must also know the request really was aborted; that is what makes the text and number checks safe.
/// </summary>
public static class DbCancellation
{
    // "The request failed to run because the batch is aborted, this can be caused by abort signal sent from client..."
    private const int ServerBatchAborted = 3980;

    private const byte FirstSeverityOfConnectionLoss = 20;

    private const string SqlClientCancelText = "Operation cancelled by user";

    public static bool IsClientCancellation(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return true;
            }

            if (current is SqlException sql && sql.Errors.Count > 0 && sql.Errors.Cast<SqlError>().All(IsCancellationError))
            {
                return true;
            }

            if (current is InvalidOperationException && current.Message.Contains(SqlClientCancelText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCancellationError(SqlError error) =>
        error.Number == ServerBatchAborted || (error.Number == 0 && error.Class < FirstSeverityOfConnectionLoss);
}
