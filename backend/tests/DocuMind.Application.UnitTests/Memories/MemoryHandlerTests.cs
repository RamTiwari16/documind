using System.Reflection;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Security;
using DocuMind.Application.Memories;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Memories;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace DocuMind.Application.UnitTests.Memories;

/// <summary>
/// Acceptance criterion N1 (handler half): the list holds only the caller's memories, oldest first; a delete removes the caller's own
/// and answers "not found" for somebody else's and for an unknown id alike (Admin included); the audit row of a delete holds the
/// memory id and no text. Both requests are for any signed-in role and are validated.
/// </summary>
public class MemoryHandlerTests
{
    private readonly MemoryWorld _w = new();

    // --- list ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_list_has_my_memories_oldest_first_with_id_text_and_time()
    {
        var newer = _w.Add("Always answer in Hindi", minutesAgo: 5);
        var older = _w.Add("Prefers short answers", minutesAgo: 60);

        var result = await _w.List();

        result.Value.ShouldBe(
            [new MemoryItem(older.Id, "Prefers short answers", older.CreatedAt), new MemoryItem(newer.Id, "Always answer in Hindi", newer.CreatedAt)]);
    }

    [Fact]
    public async Task The_list_never_holds_another_users_memory()
    {
        var mine = _w.Add("Prefers short answers");
        _w.Add("Works in the Pune office", owner: Guid.NewGuid());

        var result = await _w.List();

        result.Value.Select(m => m.Id).ShouldBe([mine.Id]);
        JsonSerializer.Serialize(result.Value).ShouldNotContain("Pune");
    }

    [Fact]
    public async Task Not_even_an_Admin_sees_other_users_memories_in_the_list()
    {
        var admin = new MemoryWorld(Role.Admin);
        admin.Add("A viewer's private preference", owner: Guid.NewGuid());

        var result = await admin.List();

        result.Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_user_without_memories_gets_an_empty_list()
    {
        (await _w.List()).Value.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    [InlineData(Role.Admin)]
    public async Task Every_signed_in_role_may_list_and_delete_their_own_memory(Role role)
    {
        var world = new MemoryWorld(role);
        var memory = world.Add("Prefers short answers");

        (await world.List()).Value.ShouldHaveSingleItem();
        (await world.Delete(memory.Id)).IsSuccess.ShouldBeTrue();
    }

    // --- delete ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deleting_my_memory_removes_it_and_leaves_my_others()
    {
        var gone = _w.Add("Prefers short answers", minutesAgo: 10);
        var kept = _w.Add("Always answer in Hindi", minutesAgo: 5);

        var result = await _w.Delete(gone.Id);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.UserMemories.ShouldHaveSingleItem().ShouldBeSameAs(kept);
        (await _w.List()).Value.Select(m => m.Id).ShouldBe([kept.Id]);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_deleted_memory_no_longer_reaches_the_prompt_contract()
    {
        var gone = _w.Add("Prefers short answers");

        await _w.Delete(gone.Id);

        (await _w.Service().ListAsync(_w.UserId, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_audit_row_of_a_delete_holds_the_memory_id_and_no_text()
    {
        var gone = _w.Add("Prefers short answers");

        await _w.Delete(gone.Id);

        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe("memory.deleted");
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(_w.UserId);
        entry.Details.ShouldBe($"memory={gone.Id}");
        JsonSerializer.Serialize(entry).ShouldNotContain("short answers");
    }

    [Fact]
    public async Task The_delete_and_its_audit_row_are_saved_together()
    {
        var gone = _w.Add("Prefers short answers");

        await _w.Delete(gone.Id);

        _w.Db.SaveCalls.ShouldBe(1);
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Somebody_elses_memory_is_not_found_and_nothing_is_deleted_audited_or_saved()
    {
        var theirs = _w.Add("Prefers short answers", owner: Guid.NewGuid());

        var result = await _w.Delete(theirs.Id);

        result.Error.ShouldBe(MemoryErrors.NotFound);
        result.Error.Type.ShouldBe(ErrorType.NotFound);
        _w.Db.UserMemories.ShouldContain(theirs);
        _w.Audit.Entries.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Not_even_an_Admin_deletes_somebody_elses_memory()
    {
        var admin = new MemoryWorld(Role.Admin);
        var theirs = admin.Add("Prefers short answers", owner: Guid.NewGuid());

        var result = await admin.Delete(theirs.Id);

        result.Error.ShouldBe(MemoryErrors.NotFound);
        admin.Db.UserMemories.ShouldContain(theirs);
        admin.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unknown_memory_gives_exactly_the_same_answer_as_somebody_elses()
    {
        var theirs = _w.Add("Prefers short answers", owner: Guid.NewGuid());

        var someoneElses = await _w.Delete(theirs.Id);
        var unknown = await _w.Delete(Guid.NewGuid());

        unknown.Error.ShouldBe(someoneElses.Error); // no existence oracle
    }

    [Fact]
    public async Task Deleting_the_same_memory_twice_is_not_found_the_second_time()
    {
        var gone = _w.Add("Prefers short answers");

        (await _w.Delete(gone.Id)).IsSuccess.ShouldBeTrue();
        (await _w.Delete(gone.Id)).Error.ShouldBe(MemoryErrors.NotFound);
    }

    // --- guard ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_signed_in_user_both_use_cases_say_not_signed_in()
    {
        var anonymous = new MemoryWorld();
        anonymous.CurrentUser.UserId = null;
        var memory = anonymous.Add("Prefers short answers");

        (await anonymous.List()).Error.ShouldBe(CommonErrors.NotSignedIn);
        (await anonymous.Delete(memory.Id)).Error.ShouldBe(CommonErrors.NotSignedIn);
        anonymous.Db.UserMemories.ShouldContain(memory);
    }

    [Fact]
    public async Task An_empty_memory_id_is_a_validation_failure_and_touches_nothing()
    {
        var memory = _w.Add("Prefers short answers");

        var result = await _w.Delete(Guid.Empty);

        result.Error.Type.ShouldBe(ErrorType.Validation);
        result.Error.Code.ShouldBe("Validation.Failed");
        _w.Db.UserMemories.ShouldContain(memory);
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public void Both_requests_are_for_any_signed_in_role_and_have_a_validator()
    {
        foreach (var request in new[] { typeof(ListMyMemoriesQuery), typeof(DeleteMyMemoryCommand) })
        {
            request.GetCustomAttribute<RequiresAuthenticationAttribute>().ShouldNotBeNull($"{request.Name} must say who may run it");
            request.GetCustomAttribute<RequiresRoleAttribute>().ShouldBeNull($"{request.Name} is for every signed-in role");
        }

        var services = new ServiceCollection().AddApplication();
        services.ShouldContain(d => d.ServiceType == typeof(IValidator<ListMyMemoriesQuery>));
        services.ShouldContain(d => d.ServiceType == typeof(IValidator<DeleteMyMemoryCommand>));
    }

    [Fact]
    public void Neither_request_carries_a_user_id_the_caller_is_always_the_signed_in_user()
    {
        foreach (var request in new[] { typeof(ListMyMemoriesQuery), typeof(DeleteMyMemoryCommand) })
        {
            request.GetProperties().Select(p => p.Name).ShouldNotContain(name => name.Contains("User", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void A_memory_item_has_exactly_an_id_a_text_and_a_time()
    {
        typeof(MemoryItem).GetProperties().Select(p => p.Name).ShouldBe(["Id", "Text", "CreatedAt"], ignoreOrder: true);
    }
}
