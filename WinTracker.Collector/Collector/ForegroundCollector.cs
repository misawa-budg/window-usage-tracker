using System.Threading.Channels;

internal static class ForegroundCollector
{
    public static async Task RunEventDrivenAsync(CancellationToken cancellationToken,
        IAppEventWriter eventWriter, CollectorSettings settings)
    {
        var excluded = new HashSet<string>(settings.ExcludedExeNames, StringComparer.OrdinalIgnoreCase);
        // Signals request fresh snapshots, not individual events; bound pending work.
        var signals = Channel.CreateBounded<CollectReason>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
        });
        int captureRequested = 1;
        void RequestCapture()
        {
            Interlocked.Exchange(ref captureRequested, 1);
            signals.Writer.TryWrite(CollectReason.WinEvent);
        }
        await using var browserHub = settings.EnableBrowserTracking
            ? new BrowserServiceHub(RequestCapture, WindowSnapshotProvider.CaptureBrowserForeground,
                storeBrowserHostnames: settings.StoreBrowserHostnames) : null;
        void ForegroundChanged()
        {
            browserHub?.ForegroundChanged();
            RequestCapture();
        }
        long capturedForeground = 0;
        using var hookPump = new WinEventHookPump(_ => ForegroundChanged(), error => signals.Writer.TryComplete(error));
        hookPump.Start();
        signals.Writer.TryWrite(CollectReason.Startup);
        using var producerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.CheckpointIntervalSeconds));
        Task producer = Task.WhenAll(ProduceTicksAsync(), WatchForegroundAsync(Win32.GetForegroundWindow,
            () => (IntPtr)Interlocked.Read(ref capturedForeground), SessionAvailability.IsInputDesktop,
            ForegroundChanged, TimeSpan.FromSeconds(1), producerCancellation.Token));
        try
        {
            await RunLoopAsync(signals.Reader, cancellationToken, eventWriter, settings,
                () =>
                {
                    // Read before the scan: a change during the scan must look like a difference.
                    Interlocked.Exchange(ref capturedForeground, Win32.GetForegroundWindow());
                    var snapshot = WindowSnapshotProvider.CaptureCurrentStates(excluded);
                    if (browserHub is not null)
                        foreach (string key in snapshot.Keys.ToArray())
                            snapshot[key] = snapshot[key] with { ServiceId = browserHub.GetService(snapshot[key], DateTimeOffset.UtcNow) };
                    return snapshot;
                },
                scanRequested: () => Interlocked.Exchange(ref captureRequested, 0) != 0,
                sessionAvailable: SessionAvailability.IsInputDesktop,
                observationInterrupted: () => browserHub?.Reset());
        }
        finally
        {
            producerCancellation.Cancel();
            await producer;
        }

        async Task ProduceTicksAsync()
        {
            try
            {
                while (await timer.WaitForNextTickAsync(producerCancellation.Token))
                    signals.Writer.TryWrite(CollectReason.Checkpoint);
            }
            catch (OperationCanceledException) when (producerCancellation.IsCancellationRequested) { }
        }
    }

    // Windows can send the foreground event before the window really is in front, and send no second one.
    // Without this check the previous app would stay "Active" until the next event or rescan.
    internal static async Task WatchForegroundAsync(Func<IntPtr> current, Func<IntPtr> captured,
        Func<bool> sessionAvailable, Action changed, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                if (current() != captured() && sessionAvailable()) changed();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    // Keep the OS adapter separate so failures and time boundaries can be tested.
    internal static async Task RunLoopAsync(ChannelReader<CollectReason> signals,
        CancellationToken cancellationToken, IAppEventWriter writer, CollectorSettings settings,
        Func<Dictionary<string, AppSnapshot>> capture, TimeProvider? clock = null,
        Func<bool>? scanRequested = null, Func<bool>? sessionAvailable = null,
        Action? observationInterrupted = null)
    {
        clock ??= TimeProvider.System;
        var tracker = new AppIntervalTracker(writer);
        DateTimeOffset lastCheckpoint = clock.GetUtcNow();
        DateTimeOffset lastScan = DateTimeOffset.MinValue;
        DateTimeOffset lastObserved = lastCheckpoint;
        try
        {
            await foreach (CollectReason reason in signals.ReadAllAsync(cancellationToken))
            {
                DateTimeOffset now = clock.GetUtcNow();
                // Do not bridge sleep, long stalls, or backwards wall-clock adjustments.
                // The floor keeps our own wait for a locked database from looking like a gap.
                TimeSpan maximumGap = TimeSpan.FromSeconds(Math.Max(settings.CheckpointIntervalSeconds * 2, 10));
                bool clockWentBackwards = now < lastObserved;
                if (clockWentBackwards || now - lastObserved > maximumGap)
                {
                    tracker.Checkpoint(lastObserved, "observation_gap", close: true);
                    observationInterrupted?.Invoke();
                    lastScan = DateTimeOffset.MinValue;
                    lastCheckpoint = now;
                    if (clockWentBackwards)
                    {
                        // Wait out small corrections to avoid overlap. After a large one, resume on the
                        // corrected clock instead of losing everything until the old time is reached.
                        if (lastObserved - now > maximumGap) lastObserved = now;
                        else continue;
                    }
                }
                if (sessionAvailable is not null && !sessionAvailable())
                {
                    tracker.Checkpoint(lastObserved, "session_unavailable", close: true);
                    observationInterrupted?.Invoke();
                    lastScan = DateTimeOffset.MinValue;
                    lastCheckpoint = lastObserved = now;
                    continue;
                }
                bool needsScan = scanRequested?.Invoke() ?? false;
                if (needsScan || reason != CollectReason.Checkpoint ||
                    now - lastScan >= TimeSpan.FromSeconds(settings.RescanIntervalSeconds))
                {
                    tracker.ApplySnapshot(capture(), now, reason == CollectReason.Checkpoint ? "rescan" : "win_event");
                    lastScan = now;
                }
                lastObserved = now;
                if (reason == CollectReason.Checkpoint ||
                    now - lastCheckpoint >= TimeSpan.FromSeconds(settings.CheckpointIntervalSeconds))
                {
                    tracker.Checkpoint(now, "checkpoint");
                    lastCheckpoint = now;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            // Never extend a failed capture into unobserved time.
            tracker.Checkpoint(lastObserved, "shutdown", close: true);
        }
    }
}
