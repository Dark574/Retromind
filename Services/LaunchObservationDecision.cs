using System.Diagnostics.CodeAnalysis;

namespace Retromind.Services;

internal enum LaunchObservationMode { ProcessName, Handoff, Direct, RootOnly, Unattributed }

internal static class LaunchObservationDecision
{
    // Choose only after attaching the root. A name can be watched even without a process handle.
    internal static LaunchObservationMode Select(bool hasWatchName, bool isDelegatedCommand,
        bool ownershipPrepared, bool hasProcess)
    {
        if (hasWatchName && ownershipPrepared)
            return LaunchObservationMode.ProcessName;
        if (isDelegatedCommand)
            return LaunchObservationMode.Handoff;
        if (!hasProcess)
            return LaunchObservationMode.Unattributed;

        // A failed attachment still permits waiting for the root's diagnostic exit code.
        return ownershipPrepared ? LaunchObservationMode.Direct : LaunchObservationMode.RootOnly;
    }

    internal static bool ShouldTrackSteam([NotNullWhen(true)] SteamProcessTrackingSession? preparedSession,
        ObservedProcessExit? handoffExit) =>
        preparedSession != null && handoffExit is null or { Code: 0 };
}
