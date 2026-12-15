using System.Diagnostics;
using MqttProbe.UI.Tests.TestHelpers;
using MqttProbe.UI.Utilities;

namespace MqttProbe.UI.Tests.Utilities;

[TestFixture]
public class RefreshCoalescerTests
{
    [Test]
    public async Task Request_InsideTheWindow_WaitsForTheWindowToElapse()
    {
        var refreshes = 0;
        using var coalescer = CreateCoalescer(windowMs: 300, () => Interlocked.Increment(ref refreshes));

        coalescer.Request();

        await Task.Delay(100);
        Volatile.Read(ref refreshes).Should().Be(0, "the refresh waits out the coalesce window");

        var refreshed = await WaitUntilAsync(() => Volatile.Read(ref refreshes) == 1, TimeSpan.FromSeconds(5));
        refreshed.Should().BeTrue("the coalesced refresh runs once the window elapses");
    }

    [Test]
    public async Task Request_AfterAnIdleWindow_RefreshesWithoutWaitingAnotherWindow()
    {
        var refreshes = 0;
        using var coalescer = CreateCoalescer(windowMs: 300, () => Interlocked.Increment(ref refreshes));

        coalescer.Request();
        await WaitUntilAsync(() => Volatile.Read(ref refreshes) == 1, TimeSpan.FromSeconds(5));

        await Task.Delay(400);

        coalescer.Request();

        var refreshed = await WaitUntilAsync(() => Volatile.Read(ref refreshes) == 2, TimeSpan.FromMilliseconds(200));
        refreshed.Should().BeTrue("an event landing after an idle window refreshes promptly");
    }

    [Test]
    public async Task Request_RightAfterARefresh_WaitsOutAFullWindow()
    {
        var refreshes = 0;
        var firstRefreshAt = 0L;
        var secondRefreshAt = 0L;
        RefreshCoalescer? active = null;
        using var coalescer = CreateCoalescer(windowMs: 300, () =>
        {
            var refresh = Interlocked.Increment(ref refreshes);
            if (refresh == 1)
            {
                Volatile.Write(ref firstRefreshAt, Stopwatch.GetTimestamp());
                active!.Request();
            }
            else if (refresh == 2)
            {
                Volatile.Write(ref secondRefreshAt, Stopwatch.GetTimestamp());
            }
        });
        active = coalescer;

        coalescer.Request();
        var bothRefreshesRan = await WaitUntilAsync(
            () => Volatile.Read(ref secondRefreshAt) != 0, TimeSpan.FromSeconds(5));
        bothRefreshesRan.Should().BeTrue();

        var elapsed = Stopwatch.GetElapsedTime(
            Volatile.Read(ref firstRefreshAt), Volatile.Read(ref secondRefreshAt));
        elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200),
            "a request made after the refresh callback starts still waits out a fresh window");
    }

    [Test]
    public void BurstOfRequests_RefreshesAtTheWindowRate()
    {
        var refreshes = 0;
        // The window never elapses on its own, so each explicit tick stands in for one window.
        using var coalescer = CreateCoalescer(windowMs: 600_000, () => Interlocked.Increment(ref refreshes));

        const int windows = 6;
        const int requestsPerWindow = 5;
        for (var window = 0; window < windows; window++)
        {
            for (var i = 0; i < requestsPerWindow; i++)
                coalescer.Request();

            coalescer.Tick();
        }

        Volatile.Read(ref refreshes).Should().Be(windows,
            "a burst of {0} requests trickles at the window rate rather than one refresh per request",
            windows * requestsPerWindow);
    }

    [Test]
    public async Task Request_Burst_CoalescesIntoASingleRefresh()
    {
        var refreshes = 0;
        var blocked = new BlockedRenderDispatcher { Hold = true };
        using var coalescer = CreateCoalescer(windowMs: 600_000, () => Interlocked.Increment(ref refreshes));
        coalescer.DispatchOverrideForTest = blocked.Dispatch;

        for (var i = 0; i < 100; i++)
            coalescer.Request();
        coalescer.Tick();
        coalescer.Tick();

        blocked.PostedCount.Should().Be(1, "a tick cannot queue a second refresh while the first is outstanding");
        Volatile.Read(ref refreshes).Should().Be(0);

        await blocked.ReleaseAsync();

        Volatile.Read(ref refreshes).Should().Be(1);
        coalescer.ExecutedCount.Should().Be(1);
        coalescer.IsPending.Should().BeFalse();
    }

    [Test]
    public void Tick_WhenDispatchTaskFaultsImmediately_ReleasesSlotForAnotherRequest()
    {
        using var coalescer = CreateCoalescer(windowMs: 600_000, () => { });
        coalescer.DispatchOverrideForTest = _ => Task.FromException(new InvalidOperationException());

        coalescer.Request();
        coalescer.Tick();

        coalescer.IsPending.Should().BeFalse();
        coalescer.DispatchOverrideForTest = work => work();
        coalescer.Request();
        coalescer.Tick();

        coalescer.ExecutedCount.Should().Be(1);
    }

    [Test]
    public async Task Tick_WhenDispatchTaskFaultsBeforeCallback_ReleasesSlotForAnotherRequest()
    {
        await VerifyDispatchFailureReleasesSlotAsync(canceled: false);
    }

    [Test]
    public async Task Tick_WhenDispatchTaskIsCanceledBeforeCallback_ReleasesSlotForAnotherRequest()
    {
        await VerifyDispatchFailureReleasesSlotAsync(canceled: true);
    }

    [Test]
    public async Task Tick_WhenOldDispatchFaultsAfterCallback_DoesNotClearNewDispatch()
    {
        using var coalescer = CreateCoalescer(windowMs: 600_000, () => { });
        var oldDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldFailureObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task>? originalCallback = null;
        Func<Task>? newCallback = null;
        var dispatches = 0;
        coalescer.DispatchFailureObservedForTest = () => oldFailureObserved.TrySetResult();
        coalescer.DispatchOverrideForTest = callback =>
        {
            if (Interlocked.Increment(ref dispatches) == 1)
            {
                originalCallback = callback;
                return oldDispatch.Task;
            }

            newCallback = callback;
            return newDispatch.Task;
        };

        coalescer.Request();
        coalescer.Tick();
        await originalCallback!();
        coalescer.Request();
        coalescer.Tick();

        oldDispatch.SetException(new InvalidOperationException());
        await oldFailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coalescer.IsPending.Should().BeTrue("the newer dispatch still owns the pending slot");
        coalescer.QueuedCount.Should().Be(2);
        await newCallback!();
        coalescer.ExecutedCount.Should().Be(2);
    }

    [Test]
    public async Task DisposeAsync_ThenRequestAndTick_DoesNothing()
    {
        var refreshes = 0;
        var coalescer = CreateCoalescer(windowMs: 600_000, () => Interlocked.Increment(ref refreshes));

        coalescer.Request();
        await coalescer.DisposeAsync();

        coalescer.Request();
        coalescer.Tick();

        coalescer.QueuedCount.Should().Be(0, "a disposed coalescer queues nothing");
        Volatile.Read(ref refreshes).Should().Be(0);
    }

    private static RefreshCoalescer CreateCoalescer(int windowMs, Action onRefresh) =>
        new(work => work(), () =>
        {
            onRefresh();
            return Task.CompletedTask;
        }, windowMs);

    private static async Task VerifyDispatchFailureReleasesSlotAsync(bool canceled)
    {
        using var coalescer = CreateCoalescer(windowMs: 600_000, () => { });
        var dispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coalescer.DispatchOverrideForTest = _ => dispatch.Task;

        coalescer.Request();
        coalescer.Tick();
        if (canceled)
            dispatch.SetCanceled();
        else
            dispatch.SetException(new InvalidOperationException());

        var released = await WaitUntilAsync(() => !coalescer.IsPending, TimeSpan.FromSeconds(5));
        released.Should().BeTrue();
        coalescer.DispatchOverrideForTest = work => work();
        coalescer.Request();
        coalescer.Tick();

        coalescer.ExecutedCount.Should().Be(1);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(5);
        return condition();
    }
}
