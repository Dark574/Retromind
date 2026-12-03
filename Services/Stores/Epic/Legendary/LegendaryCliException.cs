using System;

namespace Retromind.Services.Stores.Epic.Legendary;

internal class LegendaryCliException : Exception
{
    internal bool RequiresSignIn { get; init; }

    internal LegendaryCliException(string message)
        : base(message)
    {
    }

    internal LegendaryCliException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class LegendaryLaunchValidationException(string message) : LegendaryCliException(message);
