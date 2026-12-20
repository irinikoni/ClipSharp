namespace CS2Clipper.Core.Win32;

/// <summary>
/// Prevents Windows display/system sleep during CS2 capture so HDMI/DP audio device resets
/// do not crash valve_wmf.dll (0xC0000005). Uses a power-request handle when available and
/// falls back to the per-thread SetThreadExecutionState flag, owned by a dedicated thread,
/// when PowerCreateRequest fails.
/// </summary>
public sealed class PowerRequestScope : IDisposable
{
    private IntPtr _handle = IntPtr.Zero;
    private int _disposed;
    private Thread? _fallbackThread;
    private ManualResetEventSlim? _fallbackStop;

    public PowerRequestScope(string reason = "CS2 Clipper Recording")
    {
        if (!TryCreatePowerRequest(reason))
            StartExecutionStateFallback();
    }

    private bool TryCreatePowerRequest(string reason)
    {
        try
        {
            var ctx = new NativeMethods.REASON_CONTEXT
            {
                Version = NativeMethods.POWER_REQUEST_CONTEXT_VERSION,
                Flags = NativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                SimpleReasonString = reason,
            };
            var h = NativeMethods.PowerCreateRequest(ref ctx);
            if (h == IntPtr.Zero || h == new IntPtr(-1))
                return false;

            _handle = h;
            if (!NativeMethods.PowerSetRequest(_handle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestSystemRequired) ||
                !NativeMethods.PowerSetRequest(_handle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired))
            {
                CleanupPowerRequestHandle();
                return false;
            }
            return true;
        }
        catch
        {
            // A partially-created request must not leave keep-awake state behind.
            CleanupPowerRequestHandle();
            return false;
        }
    }

    /// <summary>
    /// SetThreadExecutionState is per-thread: the keep-awake flag must be set and cleared on
    /// the same thread. A dedicated background thread owns the flag for the whole scope
    /// lifetime, so Dispose may run on any thread (async continuations included) and the flag
    /// is still cleared on the thread that set it.
    /// </summary>
    private void StartExecutionStateFallback()
    {
        ManualResetEventSlim? stop = null;
        try
        {
            var stopEvent = new ManualResetEventSlim(false);
            stop = stopEvent;
            var thread = new Thread(() =>
            {
                try
                {
                    NativeMethods.SetThreadExecutionState(
                        NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED);
                    stopEvent.Wait();
                }
                catch { }
                finally
                {
                    // Clear on the same thread that set the flag.
                    try { NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS); } catch { }
                }
            })
            { IsBackground = true, Name = "CS2ClipperPowerKeepAwake" };

            _fallbackStop = stopEvent;
            _fallbackThread = thread;
            thread.Start();
        }
        catch
        {
            // No keep-awake mechanism available at all; recording still proceeds.
            _fallbackStop = null;
            _fallbackThread = null;
            stop?.Dispose();
        }
    }

    private void CleanupPowerRequestHandle()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;

        // Power requests are handle-based, unlike the per-thread SetThreadExecutionState flag.
        // Clear each request independently so one failure cannot skip the remaining cleanup.
        try { NativeMethods.PowerClearRequest(handle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired); } catch { }
        try { NativeMethods.PowerClearRequest(handle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestSystemRequired); } catch { }
        try { NativeMethods.CloseHandle(handle); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        CleanupPowerRequestHandle();

        var stop = Interlocked.Exchange(ref _fallbackStop, null);
        var thread = Interlocked.Exchange(ref _fallbackThread, null);
        if (stop == null) return;

        // Signal the owning thread so it clears the execution state on that same thread.
        stop.Set();
        if (thread != null && thread != Thread.CurrentThread && !thread.Join(TimeSpan.FromSeconds(5)))
        {
            // Pathological case only: leave the event to the GC rather than disposing it
            // while the owner thread may still be inside Wait(); the thread still clears
            // the flag itself before exiting, and IsBackground keeps process exit unblocked.
            return;
        }
        stop.Dispose();
    }
}
