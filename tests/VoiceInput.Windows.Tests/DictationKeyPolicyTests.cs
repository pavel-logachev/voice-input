using VoiceInput.Windows.Hotkeys;

namespace VoiceInput.Windows.Tests.Hotkeys;

public sealed class DictationKeyPolicyTests
{
    [Fact]
    public void WinHTriggersWithMaskRepeatsSwallowAndKeyUpSwallows()
    {
        var now = TimeSpan.FromSeconds(10);
        var pressed = new HashSet<int>();
        var policy = new DictationKeyPolicy(vk => pressed.Contains(vk), () => now);

        pressed.Add(DictationKeyPolicy.VirtualKeyLWin);
        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: true));

        Assert.Equal(DictationKeyDecision.SwallowAndTriggerWithMask, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
        Assert.Equal(DictationKeyDecision.SwallowOnly, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
        Assert.Equal(DictationKeyDecision.SwallowOnly, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: false));

        pressed.Remove(DictationKeyPolicy.VirtualKeyLWin);
        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: false));
    }

    [Fact]
    public void HardwareChordIsCaughtEvenBeforeOsKeyStateUpdates()
    {
        var now = TimeSpan.FromSeconds(5);
        // Simulates a single HID report where LWin and H arrive microseconds apart before GetAsyncKeyState updates.
        var policy = new DictationKeyPolicy(_ => false, () => now);

        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: true));
        now += TimeSpan.FromMilliseconds(5);
        Assert.Equal(DictationKeyDecision.SwallowAndTriggerWithMask, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }

    [Fact]
    public void StaleWinKeyAfterMissedKeyUpSelfHealsAndDoesNotBlockTypingH()
    {
        var now = TimeSpan.FromSeconds(1);
        var policy = new DictationKeyPolicy(_ => false, () => now);

        policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: true);
        // Simulate missing Win-up during UAC or Lock screen, then typing 'h' a second later.
        now += TimeSpan.FromSeconds(1);

        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }

    [Fact]
    public void RightWinPlusHIsAlsoIntercepted()
    {
        var now = TimeSpan.FromSeconds(1);
        var policy = new DictationKeyPolicy(vk => vk == DictationKeyPolicy.VirtualKeyRWin, () => now);

        Assert.Equal(DictationKeyDecision.SwallowAndTriggerWithMask, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }

    [Theory]
    [InlineData(DictationKeyPolicy.VirtualKeyLControl)]
    [InlineData(DictationKeyPolicy.VirtualKeyRControl)]
    [InlineData(DictationKeyPolicy.VirtualKeyLShift)]
    [InlineData(DictationKeyPolicy.VirtualKeyRShift)]
    [InlineData(DictationKeyPolicy.VirtualKeyLAlt)]
    [InlineData(DictationKeyPolicy.VirtualKeyRAlt)]
    public void AdditionalModifiersLetWinHPassThrough(int extraModifier)
    {
        var now = TimeSpan.FromSeconds(2);
        var pressed = new HashSet<int> { DictationKeyPolicy.VirtualKeyLWin, extraModifier };
        var policy = new DictationKeyPolicy(vk => pressed.Contains(vk), () => now);

        policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: true);
        policy.HandleKeyEvent(extraModifier, isKeyDown: true);

        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }

    [Fact]
    public void DisabledPolicyPassesThroughWinH()
    {
        var now = TimeSpan.FromSeconds(1);
        var policy = new DictationKeyPolicy(vk => vk == DictationKeyPolicy.VirtualKeyLWin, () => now, enabled: false);

        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }

    [Fact]
    public void DisablingMidPressStillSwallowsMatchingKeyUp()
    {
        var now = TimeSpan.FromSeconds(1);
        var policy = new DictationKeyPolicy(vk => vk == DictationKeyPolicy.VirtualKeyLWin, () => now, enabled: true);

        Assert.Equal(DictationKeyDecision.SwallowAndTriggerWithMask, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
        policy.Enabled = false;
        Assert.Equal(DictationKeyDecision.SwallowOnly, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: false));
        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: false));
    }

    [Fact]
    public void OurSyntheticMaskKeyAlwaysPassesThrough()
    {
        var policy = new DictationKeyPolicy(_ => true, () => TimeSpan.FromSeconds(1));

        Assert.Equal(
            DictationKeyDecision.PassThrough,
            policy.HandleKeyEvent(DictationKeyPolicy.MaskVirtualKey, isKeyDown: true, DictationKeyPolicy.MaskKeyExtraInfo));
    }

    [Fact]
    public void ResetClearsTrackedModifiers()
    {
        var now = TimeSpan.FromSeconds(1);
        var policy = new DictationKeyPolicy(_ => false, () => now);

        policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyLWin, isKeyDown: true);
        policy.Reset();

        Assert.Equal(DictationKeyDecision.PassThrough, policy.HandleKeyEvent(DictationKeyPolicy.VirtualKeyH, isKeyDown: true));
    }
}
