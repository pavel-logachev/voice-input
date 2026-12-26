namespace VoiceInput.Windows.Hotkeys;

/// <summary>
/// Prevents hardware key bounce or back-to-back Win+H / Ctrl+Shift+K triggers from stopping a toggle
/// dictation milliseconds after it started.
/// </summary>
public sealed class ToggleDebouncePolicy(Func<TimeSpan> clock, TimeSpan? minimumDuration = null)
{
    public static readonly TimeSpan DefaultMinimumDuration = TimeSpan.FromMilliseconds(250);

    private readonly Func<TimeSpan> clock = clock ?? throw new ArgumentNullException(nameof(clock));
    private readonly TimeSpan minimumDuration = minimumDuration ?? DefaultMinimumDuration;
    private readonly object sync = new();
    private TimeSpan? startedAt;

    public void MarkStarted()
    {
        lock (sync)
        {
            startedAt = clock();
        }
    }

    public void Reset()
    {
        lock (sync)
        {
            startedAt = null;
        }
    }

    public bool CanStop()
    {
        lock (sync)
        {
            if (startedAt is not { } start)
            {
                return true;
            }

            var elapsed = clock() - start;
            return elapsed < TimeSpan.Zero || elapsed >= minimumDuration;
        }
    }
}
