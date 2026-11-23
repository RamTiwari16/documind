using DocuMind.Application.Contracts.Memories;
using DocuMind.Domain.Memories;

namespace DocuMind.Application.UnitTests.Memories;

/// <summary>
/// The Memories contract the chat uses (N2: what a turn sends; N3: what a turn may save). Staging only adds to the unit of work: the
/// caller's own <c>SaveChanges</c> commits the memory together with the assistant message and the audit row.
/// </summary>
public class UserMemoriesTests
{
    private readonly MemoryWorld _w = new();

    private Task<MemoryStageResult> Stage(string text, Guid? user = null) =>
        _w.Service().StageAsync(user ?? _w.UserId, text, CancellationToken.None);

    private Task<IReadOnlyList<UserMemoryInfo>> List(Guid? user = null) =>
        _w.Service().ListAsync(user ?? _w.UserId, CancellationToken.None);

    // --- list ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_list_has_the_users_memories_oldest_first_with_their_ids()
    {
        var newer = _w.Add("Always answer in Hindi", minutesAgo: 5);
        var older = _w.Add("Prefers short answers", minutesAgo: 60);

        var memories = await List();

        memories.ShouldBe([new UserMemoryInfo(older.Id, "Prefers short answers"), new UserMemoryInfo(newer.Id, "Always answer in Hindi")]);
    }

    [Fact]
    public async Task The_list_never_holds_another_users_memory()
    {
        var mine = _w.Add("Prefers short answers");
        _w.Add("Works in Pune", owner: Guid.NewGuid());

        (await List()).Select(m => m.Id).ShouldBe([mine.Id]);
    }

    [Fact]
    public async Task A_user_without_memories_gets_an_empty_list()
    {
        _w.Add("Not mine", owner: Guid.NewGuid());

        (await List()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_list_has_at_most_20_memories()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser + 3; i++)
        {
            _w.Add($"memory {i:00}", minutesAgo: 1000 - i);
        }

        (await List()).Count.ShouldBeLessThanOrEqualTo(MemoryRules.MaxPerUser);
    }

    // --- stage: saved ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_memory_is_staged_for_the_user_with_the_time_of_now()
    {
        var result = await Stage("Prefers short answers");

        result.ShouldBe(MemoryStageResult.Saved);
        var memory = _w.Db.UserMemories.ShouldHaveSingleItem();
        memory.UserId.ShouldBe(_w.UserId);
        memory.Text.ShouldBe("Prefers short answers");
        memory.CreatedAt.ShouldBe(_w.Clock.UtcNow);
    }

    [Fact]
    public async Task Staging_never_saves_the_callers_own_save_does()
    {
        await Stage("Prefers short answers");

        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task The_text_is_trimmed()
    {
        await Stage("  Prefers short answers  ");

        _w.Db.UserMemories.Single().Text.ShouldBe("Prefers short answers");
    }

    [Fact]
    public async Task A_text_of_exactly_200_characters_is_saved()
    {
        (await Stage(new string('m', MemoryRules.MaxLength))).ShouldBe(MemoryStageResult.Saved);
    }

    [Fact]
    public async Task Hindi_text_is_saved()
    {
        (await Stage("हमेशा छोटे उत्तर दें")).ShouldBe(MemoryStageResult.Saved);

        _w.Db.UserMemories.Single().Text.ShouldBe("हमेशा छोटे उत्तर दें");
    }

    // --- stage: the 20 limit -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_20th_memory_is_saved()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser - 1; i++)
        {
            _w.Add($"memory {i:00}", minutesAgo: 100 - i);
        }

        (await Stage("the twentieth")).ShouldBe(MemoryStageResult.Saved);
    }

    [Fact]
    public async Task The_21st_memory_hits_the_limit_and_nothing_is_staged()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.Add($"memory {i:00}", minutesAgo: 100 - i);
        }

        (await Stage("the twenty-first")).ShouldBe(MemoryStageResult.LimitReached);

        _w.Db.UserMemories.Count.ShouldBe(MemoryRules.MaxPerUser);
    }

    [Fact]
    public async Task Other_users_memories_do_not_count_towards_the_limit()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.Add($"someone else {i:00}", owner: Guid.NewGuid(), minutesAgo: 100 - i);
        }

        (await Stage("mine")).ShouldBe(MemoryStageResult.Saved);
    }

    [Fact]
    public async Task After_a_delete_there_is_room_again()
    {
        for (var i = 0; i < MemoryRules.MaxPerUser; i++)
        {
            _w.Add($"memory {i:00}", minutesAgo: 100 - i);
        }

        (await Stage("one too many")).ShouldBe(MemoryStageResult.LimitReached);
        _w.Db.UserMemories.Remove(_w.Db.UserMemories[0]);

        (await Stage("one too many")).ShouldBe(MemoryStageResult.Saved);
    }

    // --- stage: duplicates -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Prefers short answers")]
    [InlineData("prefers short answers")]
    [InlineData("PREFERS SHORT ANSWERS")]
    [InlineData("  Prefers short answers \n")]
    public async Task A_duplicate_is_not_staged_again_whatever_its_case_or_spacing(string again)
    {
        _w.Add("Prefers short answers");

        (await Stage(again)).ShouldBe(MemoryStageResult.Duplicate);

        _w.Db.UserMemories.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task The_same_text_of_another_user_is_not_a_duplicate_and_reveals_nothing_about_that_user()
    {
        _w.Add("Prefers short answers", owner: Guid.NewGuid());

        (await Stage("Prefers short answers")).ShouldBe(MemoryStageResult.Saved);
    }

    [Fact]
    public async Task A_different_text_is_not_a_duplicate()
    {
        _w.Add("Prefers short answers");

        (await Stage("Prefers long answers")).ShouldBe(MemoryStageResult.Saved);
    }

    // --- stage: rejected ----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("my email is asha.rao@example.com")]
    [InlineData("call me on +91 98765 43210")]
    [InlineData("98765 43210")]
    [InlineData("my Aadhaar is 2345 6789 0123")]
    [InlineData("my aadhaar is 2345-6789-0123")]
    [InlineData("my PAN is ABCDE1234F")]
    [InlineData("my pan is abcde1234f")]
    public async Task A_blank_text_or_one_with_personal_data_is_rejected_and_nothing_is_staged(string text)
    {
        (await Stage(text)).ShouldBe(MemoryStageResult.Rejected);

        _w.Db.UserMemories.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_text_of_201_characters_is_rejected()
    {
        (await Stage(new string('m', MemoryRules.MaxLength + 1))).ShouldBe(MemoryStageResult.Rejected);

        _w.Db.UserMemories.ShouldBeEmpty();
    }

    [Fact]
    public async Task Rejection_does_not_use_up_room_or_hide_a_later_good_memory()
    {
        await Stage("my PAN is ABCDE1234F");

        (await Stage("Prefers short answers")).ShouldBe(MemoryStageResult.Saved);
    }
}
