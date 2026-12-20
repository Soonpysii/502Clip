using AgyClip.Native;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class KeepAwakeServiceTests
{
    private sealed class FakeExecutionStateProvider : IExecutionStateProvider
    {
        public List<bool> Calls { get; } = new();
        public bool ReturnValue { get; set; } = true;

        public bool SetKeepAwake(bool enable)
        {
            Calls.Add(enable);
            return ReturnValue;
        }
    }

    [Fact]
    public void KeepAwakeService_DefaultsOff_TogglesCleanly_AndReleasesOnDispose()
    {
        var provider = new FakeExecutionStateProvider();
        var events = new List<bool>();

        using (var svc = new KeepAwakeService(provider))
        {
            svc.StateChanged += (_, on) => events.Add(on);

            // Always starts disabled (session-only, never persisted)
            Assert.False(svc.IsEnabled);
            Assert.Empty(provider.Calls);

            // Toggle ON
            Assert.True(svc.Toggle());
            Assert.True(svc.IsEnabled);
            Assert.Equal([true], provider.Calls);
            Assert.Equal([true], events);

            // Redundant SetEnabled(true) is a no-op
            Assert.True(svc.SetEnabled(true));
            Assert.Single(provider.Calls);

            // Toggle OFF
            Assert.False(svc.Toggle());
            Assert.False(svc.IsEnabled);
            Assert.Equal([true, false], provider.Calls);
            Assert.Equal([true, false], events);

            // Re-enable before Dispose() to verify automatic release on app exit
            Assert.True(svc.SetEnabled(true));
            Assert.True(svc.IsEnabled);
        }

        // Dispose must release OS execution state lock
        Assert.Equal([true, false, true, false], provider.Calls);

        // Fresh instance after restart always starts OFF
        using var restarted = new KeepAwakeService(new FakeExecutionStateProvider());
        Assert.False(restarted.IsEnabled);
    }

    [Fact]
    public void KeepAwakeService_RemainsOffIfOsCallFails()
    {
        var provider = new FakeExecutionStateProvider { ReturnValue = false };
        using var svc = new KeepAwakeService(provider);

        Assert.False(svc.Toggle());
        Assert.False(svc.IsEnabled);
        Assert.Equal([true], provider.Calls);
    }

    [Fact]
    public void TransferHold_ComposesCleanlyWithManualToggle()
    {
        var provider = new FakeExecutionStateProvider();
        using (var svc = new KeepAwakeService(provider))
        {
            // Transfer hold acquires OS lock without flipping manual IsEnabled
            svc.SetTransferHold(true);
            Assert.False(svc.IsEnabled);
            Assert.True(svc.IsOsKeepAwakeActive);
            Assert.Equal([true], provider.Calls);

            // Releasing transfer hold when manual is OFF releases OS lock
            svc.SetTransferHold(false);
            Assert.False(svc.IsOsKeepAwakeActive);
            Assert.Equal([true, false], provider.Calls);

            // Manual ON + Transfer hold ON -> releasing transfer keeps OS lock ON
            Assert.True(svc.SetEnabled(true));
            svc.SetTransferHold(true);
            svc.SetTransferHold(false);
            Assert.True(svc.IsEnabled);
            Assert.True(svc.IsOsKeepAwakeActive);
            Assert.Equal([true, false, true], provider.Calls);
        }

        // Dispose releases OS lock
        Assert.Equal([true, false, true, false], provider.Calls);
    }
}
