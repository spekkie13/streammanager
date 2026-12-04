using SpekkieTwitchBot.Systems.Twitch.Infrastructure;

namespace SpekkieTwitchBot.Tests;

public class ReconnectBackoffTests
{
    [Fact]
    public void Next_FirstDelay_IsShort()
    {
        ReconnectBackoff backoff = new();

        TimeSpan first = backoff.Next();

        Assert.Equal(1, backoff.Attempt);
        Assert.InRange(first.TotalMilliseconds, 500, 750);
    }

    [Fact]
    public void Next_Grows_WithEachAttempt()
    {
        ReconnectBackoff backoff = new();

        TimeSpan first = backoff.Next();
        TimeSpan second = backoff.Next();
        TimeSpan third = backoff.Next();

        // Jitter is 0-250ms, well under the gap between consecutive doublings.
        Assert.True(second > first, $"{second} should exceed {first}");
        Assert.True(third > second, $"{third} should exceed {second}");
    }

    [Fact]
    public void Next_IsCappedAtThirtySeconds()
    {
        ReconnectBackoff backoff = new();

        for (int i = 0; i < 50; i++)
        {
            TimeSpan delay = backoff.Next();
            Assert.True(delay <= TimeSpan.FromSeconds(30), $"attempt {i} gave {delay}");
        }
    }

    [Fact]
    public void Next_AtTheCap_StillJitters_SoSocketsDoNotRetryInLockstep()
    {
        ReconnectBackoff backoff = new();
        for (int i = 0; i < 10; i++) backoff.Next();

        HashSet<TimeSpan> capped = Enumerable.Range(0, 20).Select(_ => backoff.Next()).ToHashSet();

        Assert.True(capped.Count > 1, "every capped delay was identical");
    }

    [Fact]
    public void Attempt_StopsClimbing_SoTheCounterStaysMeaningful()
    {
        ReconnectBackoff backoff = new();

        for (int i = 0; i < 50; i++) backoff.Next();

        Assert.Equal(8, backoff.Attempt);
    }

    [Fact]
    public void Reset_StartsTheNextOutageFromAShortDelayAgain()
    {
        ReconnectBackoff backoff = new();
        for (int i = 0; i < 6; i++) backoff.Next();

        backoff.Reset();
        TimeSpan afterReset = backoff.Next();

        Assert.Equal(1, backoff.Attempt);
        Assert.InRange(afterReset.TotalMilliseconds, 500, 750);
    }
}
