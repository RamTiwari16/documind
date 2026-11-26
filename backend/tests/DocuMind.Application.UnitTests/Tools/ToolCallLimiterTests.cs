using DocuMind.Application.Tools;
using DocuMind.Application.UnitTests.TestSupport;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>The cap per context token (plan N2): bounded replay of a token, and a counter that cannot grow without limit.</summary>
public class ToolCallLimiterTests
{
    private readonly FakeClock _clock = FakeClock.At2026();

    private InMemoryToolCallLimiter Limiter(int max = 5) => new(new FixedToolSettings(max), _clock);

    [Fact]
    public void A_token_may_make_the_configured_number_of_calls_and_no_more()
    {
        var limiter = Limiter(5);
        var expires = _clock.UtcNow.AddSeconds(120);

        Enumerable.Range(0, 5).Select(_ => limiter.TryAcquire("jti", expires)).ShouldAllBe(allowed => allowed);
        limiter.TryAcquire("jti", expires).ShouldBeFalse();
        limiter.TryAcquire("jti", expires).ShouldBeFalse();
    }

    [Fact]
    public void Tokens_are_counted_separately()
    {
        var limiter = Limiter(1);
        var expires = _clock.UtcNow.AddSeconds(120);

        limiter.TryAcquire("a", expires).ShouldBeTrue();
        limiter.TryAcquire("b", expires).ShouldBeTrue();
        limiter.TryAcquire("a", expires).ShouldBeFalse();
    }

    [Fact]
    public void The_cap_is_exact_under_concurrent_calls()
    {
        var limiter = Limiter(5);
        var expires = _clock.UtcNow.AddSeconds(120);

        var results = Enumerable.Range(0, 200).AsParallel().Select(_ => limiter.TryAcquire("jti", expires)).ToList();

        results.Count(allowed => allowed).ShouldBe(5);
    }

    [Fact]
    public void Entries_of_expired_tokens_are_forgotten_so_the_counter_does_not_grow_for_ever()
    {
        var limiter = Limiter();
        for (var i = 0; i < 200; i++)
        {
            limiter.TryAcquire($"jti-{i}", _clock.UtcNow.AddSeconds(120));
        }

        limiter.TrackedTokens.ShouldBe(200);

        _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
        limiter.TryAcquire("fresh", _clock.UtcNow.AddSeconds(120));

        limiter.TrackedTokens.ShouldBe(1);
    }

    [Fact]
    public void When_far_too_many_live_tokens_are_tracked_a_new_one_is_refused_rather_than_remembered()
    {
        var limiter = Limiter();
        var expires = _clock.UtcNow.AddSeconds(120);
        for (var i = 0; i < InMemoryToolCallLimiter.MaxTrackedTokens; i++)
        {
            limiter.TryAcquire($"jti-{i}", expires).ShouldBeTrue();
        }

        limiter.TryAcquire("one-too-many", expires).ShouldBeFalse();
        limiter.TryAcquire("jti-0", expires).ShouldBeTrue("a token that is already tracked keeps its own budget");
    }
}
