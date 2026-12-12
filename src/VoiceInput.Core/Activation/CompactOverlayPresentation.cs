namespace VoiceInput.Core.Activation;

public enum CompactOverlayActivity
{
    Meter,
    Progress,
}

public readonly record struct CompactOverlayPresentation(
    string Title,
    CompactOverlayActivity Activity,
    bool ShowTitle = true)
{
    public static CompactOverlayPresentation For(ActivationVisualState state)
    {
        return state switch
        {
            ActivationVisualState.Listening =>
                new CompactOverlayPresentation("Слушаю", CompactOverlayActivity.Meter, ShowTitle: false),
            ActivationVisualState.Processing =>
                new CompactOverlayPresentation("Распознаю", CompactOverlayActivity.Progress, ShowTitle: true),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };
    }
}
