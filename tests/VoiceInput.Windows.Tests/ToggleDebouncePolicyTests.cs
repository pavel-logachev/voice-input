using VoiceInput.Windows.Hotkeys;

namespace VoiceInput.Windows.Tests.Hotkeys;

public sealed class ToggleDebouncePolicyTests
{
    [Fact]
    public void StopsAreBlockedInsideDebounceWindowAndAllowedAfterwards()
    {
        var now = TimeSpan.FromSeconds(10);
        var policy = new ToggleDebouncePolicy(() => now, TimeSpan.FromMilliseconds(250));

        policy.MarkStarted();
        Assert.False(policy.CanStop());

        now += TimeSpan.FromMilliseconds(249);
        Assert.False(policy.CanStop());

        now += TimeSpan.FromMilliseconds(1);
        Assert.True(policy.CanStop());
    }

    [Fact]
    public void ResetClearsStartTime()
    {
        var now = TimeSpan.FromSeconds(10);
        var policy = new ToggleDebouncePolicy(() => now, TimeSpan.FromMilliseconds(250));

        policy.MarkStarted();
        Assert.False(policy.CanStop());

        policy.Reset();
        Assert.True(policy.CanStop());
    }
}
