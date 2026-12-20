namespace CS2Clipper.Core.Recording;

/// <summary>
/// Prevents legacy demo_goto retries from restarting a seek that CS2 is already processing.
/// </summary>
internal sealed class LegacySeekRetryGate
{
    internal const double FallbackRetrySeconds = 5.0;
    internal const double ActiveSkipRetrySeconds = 60.0;

    private DateTime? _lastCommandAt;
    private DateTime? _skipStartedAt;

    public void OnCommandSent(DateTime now)
    {
        _lastCommandAt = now;
        _skipStartedAt = null;
    }

    public void OnSkipStarted(DateTime now)
    {
        _skipStartedAt = now;
        _lastCommandAt = now;
    }

    public void OnSkipFinished()
    {
        _skipStartedAt = null;
    }

    public bool ShouldRetry(DateTime now, int currentTick, int expectedSkipTick, bool locked)
    {
        if (locked || _lastCommandAt is not { } lastCommandAt ||
            currentTick + 256 >= expectedSkipTick)
            return false;

        var retryAfter = _skipStartedAt.HasValue ? ActiveSkipRetrySeconds : FallbackRetrySeconds;
        return (now - lastCommandAt).TotalSeconds >= retryAfter;
    }
}
