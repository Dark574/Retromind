using Retromind.Services.Downloads;

namespace Retromind.Tests.Services;

public sealed class GogStagingConfirmationAccessTests
{
    [Fact]
    public async Task RetryWaitsForTheSelectedConfirmationAndPreventsNewOnesUntilItFinishes()
    {
        var access = new GogStagingConfirmationAccess();
        Assert.True(access.TryBeginBackgroundConfirmation());

        var confirmation = access.TryBeginRetry()!;
        Assert.False(confirmation.IsCompleted);
        Assert.Null(access.TryBeginRetry());
        Assert.False(access.TryBeginBackgroundConfirmation());

        access.EndBackgroundConfirmation(null);
        Assert.True(confirmation.IsCompletedSuccessfully);
        Assert.Null(await confirmation);
        Assert.False(access.TryBeginBackgroundConfirmation());

        access.EndRetry();
        Assert.True(access.TryBeginBackgroundConfirmation());
        access.EndBackgroundConfirmation(null);
    }

    [Fact]
    public async Task CancellingTheWaitLeavesTheExistingConfirmationReservedForTheNextRetry()
    {
        var access = new GogStagingConfirmationAccess();
        Assert.True(access.TryBeginBackgroundConfirmation());
        using var cancellation = new CancellationTokenSource();

        var confirmation = access.TryBeginRetry()!;
        var wait = confirmation.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        access.EndRetry();

        Assert.Same(confirmation, access.TryBeginRetry());
        Assert.False(confirmation.IsCompleted);
        access.EndBackgroundConfirmation(null);
        Assert.True(confirmation.IsCompletedSuccessfully);
        access.EndRetry();
        Assert.True(access.TryBeginRetry()!.IsCompletedSuccessfully);
        access.EndRetry();
    }
}
