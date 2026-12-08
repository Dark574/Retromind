using System;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog.Comet;

internal interface IGogCometGameSession : IAsyncDisposable
{
    Task CompleteAsync(CancellationToken ct = default);
}

internal interface IGogCometSessionService
{
    Task<IGogCometGameSession?> TryStartAsync(
        MediaItem item,
        Action<CometProcessLifetime> startProcess,
        CancellationToken ct = default);
}
