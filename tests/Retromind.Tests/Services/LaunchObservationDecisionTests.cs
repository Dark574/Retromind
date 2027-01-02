using Retromind.Services;

namespace Retromind.Tests.Services;

public sealed class LaunchObservationDecisionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitNameTakesPriorityEvenWithoutAHandle(bool hasProcess)
    {
        Assert.Equal(LaunchObservationMode.ProcessName, LaunchObservationDecision.Select(
            hasWatchName: true, isDelegatedCommand: true, ownershipPrepared: true, hasProcess));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HandoffDoesNotBecomeADirectSession(bool hasProcess)
    {
        Assert.Equal(LaunchObservationMode.Handoff, LaunchObservationDecision.Select(
            hasWatchName: false, isDelegatedCommand: true, ownershipPrepared: true, hasProcess));
    }

    [Fact]
    public void DirectObservationRequiresAHandle()
    {
        Assert.Equal(LaunchObservationMode.Direct, LaunchObservationDecision.Select(
            hasWatchName: false, isDelegatedCommand: false, ownershipPrepared: true, hasProcess: true));
        Assert.Equal(LaunchObservationMode.Unattributed, LaunchObservationDecision.Select(
            hasWatchName: false, isDelegatedCommand: false, ownershipPrepared: true, hasProcess: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedAttachmentAllowsOnlyTheRootExit(bool hasWatchName)
    {
        Assert.Equal(LaunchObservationMode.RootOnly, LaunchObservationDecision.Select(
            hasWatchName, isDelegatedCommand: false, ownershipPrepared: false, hasProcess: true));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(23, false)]
    public void SteamRequiresPreparationAndNoHandoffError(int? exitCode, bool track)
    {
        var session = new SteamProcessTrackingSession(1, 123, "Fixture", new HashSet<SteamProcessIdentity>());
        ObservedProcessExit? exit = exitCode is int code ? new(code, ObservedExitSource.Handoff) : null;

        Assert.False(LaunchObservationDecision.ShouldTrackSteam(null, exit));
        Assert.Equal(track, LaunchObservationDecision.ShouldTrackSteam(session, exit));
    }
}
