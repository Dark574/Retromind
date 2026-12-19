using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;

namespace Retromind.Views;

internal static class DesktopDialogs
{
    internal static async Task<bool> ShowConfirmAsync(Window owner, string message, string? title = null,
        IReadOnlyList<string>? details = null, bool preferCancel = false, bool constrainDetailsWidth = false, string? detailsHeading = null,
        string? confirmLabel = null, string? cancelLabel = null, bool expandDetails = false)
    {
        if (!await WaitForVisibleOwnerAsync(owner))
            return false;
        var dialog = new ConfirmView { DataContext = message };
        if (title != null)
            dialog.Title = title;
        dialog.SetButtonLabels(confirmLabel, cancelLabel);
        if (details is { Count: > 0 })
            dialog.ShowDetails(details, constrainDetailsWidth, detailsHeading, expandDetails);
        if (preferCancel)
            dialog.PreferCancel();
        var result = await dialog.ShowDialog<bool>(owner);
        return result;
    }

    internal static async Task ShowInfoAsync(Window owner, string message, bool showCopyButton = true)
    {
        await UiThreadHelper.InvokeAsync(async () =>
        {
            if (!await WaitForVisibleOwnerAsync(owner))
                return;
            var dialog = new InfoView
            {
                DataContext = message,
                ShowCopyButton = showCopyButton
            };
            await dialog.ShowDialog<bool>(owner);
        });
    }

    private static async Task<bool> WaitForVisibleOwnerAsync(Window owner)
    {
        if (owner.PlatformImpl == null || owner.IsVisible)
            return owner.IsVisible;

        // An operation may reach a confirmation after BigMode has hidden its owner.
        // Wait without creating a modal window, and release the operation before close cleanup.
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Opened += Opened;
        owner.Closing += Closing;
        owner.Closed += Closed;
        try { return await ready.Task && owner is { IsVisible: true, PlatformImpl: not null }; }
        finally
        {
            owner.Opened -= Opened;
            owner.Closing -= Closing;
            owner.Closed -= Closed;
        }

        void Opened(object? sender, EventArgs args) => ready.TrySetResult(true);
        void Closing(object? sender, WindowClosingEventArgs args) => ready.TrySetResult(false);
        void Closed(object? sender, EventArgs args) => ready.TrySetResult(false);
    }
}
