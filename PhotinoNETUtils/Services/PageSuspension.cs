using JetBrains.Annotations;
using Photino.NET;
using PhotinoNetUtils.Extensions;
using PhotinoNetUtils.Utils;
using Serilog;

namespace PhotinoNetUtils.Services;

/// <summary>
///     Drops the page of a window that stays hidden, and brings it back when the window is shown.
/// </summary>
/// <remarks>
///     <para>
///         A loaded interface is most of what an app that lives in the tray holds in memory. A
///         platform that can freeze the page (Windows) keeps it and resumes without a reload; one
///         that can only drop it (Linux) loads the page again, which costs one page load.
///     </para>
///     <para>
///         The delay is what keeps a window that is opened again quickly exactly as fast as before:
///         nothing happens while the window is out of sight for less than that. Call
///         <see cref="Hidden" /> from wherever the window is hidden, and <see cref="Shown" /> before
///         it is shown, so a dropped page starts loading before it appears.
///     </para>
/// </remarks>
[PublicAPI]
public sealed class PageSuspension : IDisposable
{
    private readonly TimeSpan _delay;
    private readonly Lock _gate = new();
    private readonly PhotinoWindow _window;
    private bool _disposed;
    private CancellationTokenSource? _pending;
    private bool _suspended;

    /// <param name="window">The window whose page is dropped while it is hidden.</param>
    /// <param name="delay">How long the window has to stay hidden before the page is dropped.</param>
    public PageSuspension(PhotinoWindow window, TimeSpan delay)
    {
        ArgumentNullException.ThrowIfNull(window);

        _window = window;
        _delay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>Whether the page is currently dropped or frozen.</summary>
    public bool IsSuspended
    {
        get
        {
            lock (_gate)
                return _suspended;
        }
    }

    /// <summary>
    ///     Raised after the page was dropped. Anything pushed to the interface has to wait until it
    ///     reports ready again, or the push lands on a page that is not there.
    /// </summary>
    public event Action? Suspended;

    /// <summary>
    ///     Raised after a resume, before the window is shown. The interface has to be asked to report
    ///     in: a frozen page answers at once, a dropped one when it has loaded again.
    /// </summary>
    public event Action? Resumed;

    /// <summary>The window went out of sight; the page is dropped once it stayed hidden long enough.</summary>
    public void Hidden()
    {
        CancellationTokenSource cts;

        lock (_gate)
        {
            if (_disposed)
                return;

            _pending?.Cancel();
            _pending?.Dispose();

            cts = new CancellationTokenSource();
            _pending = cts;
        }

        _ = Task.Delay(_delay, cts.Token).ContinueWith(task =>
        {
            if (!task.IsCanceled)
                Suspend();
        }, TaskScheduler.Default);
    }

    /// <summary>The window is about to be shown; a dropped page starts loading before it appears.</summary>
    public void Shown()
    {
        CancellationTokenSource? pending;

        lock (_gate)
        {
            if (_disposed)
                return;

            pending = _pending;
            _pending = null;
        }

        pending?.Cancel();
        pending?.Dispose();

        Resume();
    }

    public void Dispose()
    {
        CancellationTokenSource? pending;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            pending = _pending;
            _pending = null;
            _suspended = false;
        }

        pending?.Cancel();
        pending?.Dispose();
    }

    private void Suspend()
    {
        var state = PhotinoPageState.Unsupported;

        Try.Run(() => _window.Invoke(() => state = _window.SetPageSuspended(true)))
            .OnFailure(ex => Log.Debug(ex, "Could not suspend the page"));

        if (state == PhotinoPageState.Unsupported)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            _suspended = true;
        }

        Log.Information("Dropped the hidden page");
        Suspended?.Invoke();
    }

    private void Resume()
    {
        bool wasSuspended;

        lock (_gate)
        {
            wasSuspended = _suspended;
            _suspended = false;
        }

        // Always asked, not only when the flag says so: a suspend that landed while the window was
        // being shown leaves the page suspended with the flag already cleared, and the window then
        // shows an empty frame no navigation fills in. Resuming a loaded page costs one call.
        var state = PhotinoPageState.Unsupported;

        Try.Run(() => _window.Invoke(() => state = _window.SetPageSuspended(false)))
            .OnFailure(ex => Log.Debug(ex, "Could not resume the page"));

        if (wasSuspended)
        {
            Log.Information("Restored the page ({State})", state);
            Resumed?.Invoke();
        }
    }
}
