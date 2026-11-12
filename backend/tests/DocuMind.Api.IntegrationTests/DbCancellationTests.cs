using System.Reflection;
using DocuMind.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Builds SqlException objects with chosen error lists. SqlClient has no public way to do that, so this reaches its internals by
/// reflection (matching parameters by name); if a SqlClient upgrade changes them the tests fail loudly instead of passing.
/// The shapes themselves were observed from real aborts, kills and faults against SQL Server.
/// </summary>
internal static class SqlExceptionFactory
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static SqlException Create(params (int Number, byte Class)[] errors)
    {
        var collection = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        var add = typeof(SqlErrorCollection).GetMethod("Add", All, [typeof(SqlError)])
            ?? throw new InvalidOperationException("SqlErrorCollection.Add(SqlError) was not found; SqlClient changed.");
        var errorConstructor = typeof(SqlError).GetConstructors(All).OrderByDescending(c => c.GetParameters().Length).First();

        foreach (var (number, errorClass) in errors)
        {
            var arguments = errorConstructor.GetParameters().Select(p => p.Name switch
            {
                "infoNumber" => number,
                "errorState" => (byte)0,
                "errorClass" => errorClass,
                "server" => "test-server",
                "errorMessage" => "a test error",
                "procedure" => string.Empty,
                "lineNumber" => Convert.ChangeType(0, p.ParameterType, System.Globalization.CultureInfo.InvariantCulture),
                "win32ErrorCode" => Convert.ChangeType(0, p.ParameterType, System.Globalization.CultureInfo.InvariantCulture), // int or uint, by version
                _ => DefaultFor(p),
            }).ToArray();
            add.Invoke(collection, [errorConstructor.Invoke(arguments)]);
        }

        var create = typeof(SqlException).GetMethods(All)
            .Where(m => m.Name == "CreateException" && m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == typeof(SqlErrorCollection)
                        && m.GetParameters()[1].ParameterType == typeof(string))
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault() ?? throw new InvalidOperationException("SqlException.CreateException was not found; SqlClient changed.");
        var createArguments = create.GetParameters().Select((p, i) => i switch { 0 => collection, 1 => "16.0.0", _ => DefaultFor(p) }).ToArray();
        return (SqlException)create.Invoke(null, createArguments)!;
    }

    private static object? DefaultFor(ParameterInfo parameter) =>
        parameter.HasDefaultValue ? parameter.DefaultValue
        : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType)
        : null;
}

/// <summary>
/// Which database exceptions mean "the client went away". Every case here is a shape that real SQL Server and SqlClient produce,
/// found by probing aborts, kills, timeouts and deadlocks: what is accepted must be a cancellation, and everything else, above
/// all a real fault that happens to coincide with an abort, must stay an error.
/// </summary>
public class DbCancellationTests
{
    [Fact]
    public void The_client_side_cancellation_error_pair_is_a_cancellation_however_it_is_wrapped()
    {
        var cancelled = SqlExceptionFactory.Create((0, 11), (0, 11)); // "A severe error occurred..." + "Operation cancelled by user"

        DbCancellation.IsClientCancellation(cancelled).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new DbUpdateException("save failed", cancelled)).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new InvalidOperationException("transient failure", cancelled)).ShouldBeTrue();
    }

    [Fact]
    public void The_server_side_aborted_batch_error_is_a_cancellation()
    {
        var aborted = SqlExceptionFactory.Create((3980, 16), (0, 11)); // raised by the SERVER when the client's attention arrives

        DbCancellation.IsClientCancellation(new InvalidOperationException("transient failure", aborted)).ShouldBeTrue();
    }

    [Fact]
    public void The_bare_cancelled_by_user_exception_is_a_cancellation_alone_or_wrapped()
    {
        var bare = new InvalidOperationException("Operation cancelled by user.");

        DbCancellation.IsClientCancellation(bare).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new DbUpdateException("save failed", bare)).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new OperationCanceledException()).ShouldBeTrue();
        DbCancellation.IsClientCancellation(new TaskCanceledException()).ShouldBeTrue();
    }

    public static TheoryData<string, int[], byte[]> RealFaults => new()
    {
        { "deadlock victim", [1205], [13] },
        { "command timeout", [-2], [11] },
        { "lock timeout", [1222], [16] },
        { "unreachable server", [258], [20] },
        { "missing object", [208], [16] },
        { "session killed", [596, 0], [21, 20] },
        { "a lone severe error", [0], [20] },
        { "cancellation mixed with a real error", [0, 1205], [11, 13] },
    };

    [Theory]
    [MemberData(nameof(RealFaults))]
    public void A_real_database_fault_is_never_taken_for_a_cancellation(string description, int[] numbers, byte[] classes)
    {
        var fault = SqlExceptionFactory.Create(numbers.Zip(classes, (n, c) => (n, c)).ToArray());

        DbCancellation.IsClientCancellation(fault).ShouldBeFalse(description);
        DbCancellation.IsClientCancellation(new DbUpdateException("save failed", fault)).ShouldBeFalse(description);
        DbCancellation.IsClientCancellation(new InvalidOperationException("transient failure", fault)).ShouldBeFalse(description);
    }

    [Fact]
    public void Text_that_merely_mentions_the_cancellation_message_is_not_a_cancellation()
    {
        // The bare-exception shape is matched on the WHOLE message, so unrelated text that happens to contain it does not count.
        DbCancellation.IsClientCancellation(new InvalidOperationException("The user wrote: Operation cancelled by user, please retry")).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new InvalidOperationException("Operation cancelled by user is what the report says")).ShouldBeFalse();
    }

    [Fact]
    public void Plain_exceptions_that_are_not_cancellations_are_not_cancellations()
    {
        DbCancellation.IsClientCancellation(new InvalidOperationException("a real bug")).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new DbUpdateConcurrencyException()).ShouldBeFalse();
        DbCancellation.IsClientCancellation(new FakeDbException()).ShouldBeFalse();
    }
}
