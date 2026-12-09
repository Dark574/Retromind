using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class CometStreamReleaseTests
{
    [Theory]
    [InlineData("natural")]
    [InlineData("direct")]
    [InlineData("cancel-completion")]
    [InlineData("concurrent")]
    [InlineData("dispose-failure")]
    public async Task SessionRelease_ClosesOwnedPipes(string path)
    {
        using var fixture = new Fixture(ready: true);
        var result = await ReleaseSessionAsync(fixture, path);

        Assert.True(result.Exited);
        Assert.Equal(2, result.CompletedReaders);
        Assert.Empty(result.After);
    }

    [Theory]
    [InlineData("early-exit")]
    [InlineData("cancel-readiness")]
    [InlineData("cancel-before-stdin-write")]
    [InlineData("partial-initialization")]
    public async Task StartupFailure_ClosesOwnedPipes(string path)
    {
        using var fixture = new Fixture(ready: false);
        using var cancellation = new CancellationTokenSource();
        var injected = new CometProcessException("Test interruption after OS start");
        var startup = fixture.Runner.StartAsync(new CometCredentials("test", "test", "123", "test"),
            cancellation.Token, lifetime =>
            {
                fixture.Start(lifetime);
                if (path == "partial-initialization")
                    throw injected;
                if (path == "cancel-before-stdin-write")
                    cancellation.Cancel();
            });
        if (path is "early-exit" or "cancel-readiness")
        {
            await fixture.WaitForInputAsync();
            Assert.False(startup.IsCompleted);
            Assert.Equal(2, fixture.PipesInHost().Length);
            if (path == "early-exit")
                fixture.ReleaseChild();
            else
                cancellation.Cancel();
        }

        if (cancellation.IsCancellationRequested)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(Deadline));
        else
        {
            var failure = await Assert.ThrowsAsync<CometProcessException>(() => startup.WaitAsync(Deadline));
            if (path == "early-exit")
                Assert.Contains("code 74", failure.Message, StringComparison.Ordinal);
            else
                Assert.Same(injected, failure);
        }
        Assert.True(fixture.Lifetime.Exit.IsCompletedSuccessfully);
        Assert.Empty(fixture.PipesInHost());
    }

    internal static async Task MeasureAsync(string outputPath, int sessions)
    {
        var startCount = Snapshot().Length;
        var fixtures = new List<Fixture>();
        await using var output = File.CreateText(outputPath);
        try
        {
            for (var index = 1; index <= sessions; index++)
            {
                var fixture = new Fixture(ready: true);
                fixtures.Add(fixture);
                var result = await ReleaseSessionAsync(fixture, "natural");
                var descriptors = Snapshot();
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    Index = index,
                    HostPid = Environment.ProcessId,
                    StartCount = startCount,
                    Total = descriptors.Length,
                    AllSessionPipes = descriptors.Count(fd => fixtures.Any(session => session.Pipes.Contains(fd.Target))),
                    LiveSidecars = fixtures.Count(session => !session.Lifetime.Exit.IsCompletedSuccessfully),
                    Result = result
                }));
            }
        }
        finally
        {
            foreach (var fixture in fixtures)
                fixture.Dispose();
        }
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static async Task<ReleaseObservation> ReleaseSessionAsync(Fixture fixture, string path)
    {
        using var http = new HttpClient(new CometShutdownProbeHost.OfflineHttp());
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "synthetic-refresh");
        var credentials = new GogCometCredentialProvider(new GogAuthService(
            secrets, new GogOAuthClient(http), new GogPkceService(), new RecordingErrorService()));
        var service = new GogCometSessionService(fixture.Resolver, credentials, fixture.Runner);
        var item = new MediaItem("Comet pipe fixture")
        {
            CustomFields = { [CustomFieldKeyHelper.StoreProviderId] = "gog", [CustomFieldKeyHelper.StoreGameId] = "123" }
        };
        var gameSession = await service.TryStartAsync(item, fixture.Start).WaitAsync(Deadline);
        Assert.NotNull(gameSession);
        var session = Field<CometProcessRunner.CometProcessSession>(gameSession, "<processSession>P");
        Task[] readers = [Field<Task>(session, "_stdoutTask"), Field<Task>(session, "_stderrTask")];
        Assert.False(session.HasExited);
        Assert.Equal(2, fixture.PipesInHost().Length);
        using var completion = new CancellationTokenSource();
        var timer = Stopwatch.StartNew();
        switch (path)
        {
            case "natural":
            case "cancel-completion":
                var pending = gameSession.CompleteAsync(completion.Token);
                Assert.False(pending.IsCompleted);
                if (path == "natural")
                    fixture.ReleaseChild();
                else
                    completion.Cancel();
                await pending.WaitAsync(Deadline);
                break;
            case "concurrent":
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                SetField(session, "_stderrTask", Task.WhenAll(readers[1], gate.Task));
                var first = session.DisposeAsync().AsTask();
                var second = session.DisposeAsync().AsTask();
                try
                {
                    Assert.Same(first, second);
                    await fixture.Lifetime.Exit.WaitAsync(Deadline);
                    await Task.WhenAll(readers).WaitAsync(Deadline);
                    Assert.False(first.IsCompleted);
                    Assert.Equal(2, fixture.PipesInHost().Length);
                }
                finally
                {
                    gate.TrySetResult();
                    await Task.WhenAll(first, second).WaitAsync(Deadline);
                }
                break;
            case "dispose-failure":
                // Fault the log's disposal without changing the Sidecar or the other cleanup operations.
                await fixture.WaitForInputAsync();
                var log = Field<CometProcessRunner.CometDiagnosticLog>(session, "_diagnosticLog");
                await fixture.WaitForDiagnosticAsync();
                using (var original = Field<StreamWriter>(log, "_writer")!)
                {
                    var failure = new FailingWriter(original.BaseStream);
                    SetField(log, "_writer", failure);
                    var release = session.DisposeAsync().AsTask();
                    Assert.Same(failure.Error, await Assert.ThrowsAsync<IOException>(() => release.WaitAsync(Deadline)));
                    Assert.Same(release, session.DisposeAsync().AsTask());
                    Assert.True(Field<bool>(fixture.Lifetime, "_disposed"));
                }
                break;
            default:
                await gameSession.DisposeAsync().AsTask().WaitAsync(Deadline);
                break;
        }

        return new ReleaseObservation(fixture.ChildId, fixture.Before, fixture.PipesInHost(),
            fixture.Lifetime.Exit.IsCompletedSuccessfully, readers.Count(task => task.IsCompletedSuccessfully),
            timer.Elapsed.TotalMilliseconds);
    }

    private static FieldInfo FindField(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Missing test observation field {name}.");

    private static T Field<T>(object target, string name) => (T)FindField(target, name).GetValue(target)!;

    private static void SetField(object target, string name, object value) => FindField(target, name).SetValue(target, value);

    private static Descriptor[] Snapshot() => Directory.GetFileSystemEntries("/proc/self/fd")
        .Select(path => new Descriptor(Path.GetFileName(path), new FileInfo(path).LinkTarget))
        .Where(fd => fd.Target != null)
        .ToArray();

    private sealed record Descriptor(string Number, string? Target);

    private sealed record ReleaseObservation(
        int ChildId, Descriptor[] Before, Descriptor[] After, bool Exited, int CompletedReaders, double ReleaseMs);

    private sealed class FailingWriter(Stream stream) : StreamWriter(stream, leaveOpen: true)
    {
        internal IOException Error { get; } = new("Synthetic log disposal failure.");

        protected override void Dispose(bool disposing) => throw Error;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();
        // Keep the original stream objects alive without invoking Process's accessors, which change ownership.
        private IDisposable[] _streams = [];

        internal Fixture(bool ready)
        {
            _temp.CreateFile("probe-profile", "");
            CometProbeProgram.MakeStreamFixture(_temp.GetPath(CometExecutableResolver.ExecutableName),
                _temp.RootPath, ready ? "ready" : "blocked");
            Resolver = new CometExecutableResolver(_temp.RootPath, appDir: null);
            Runner = new CometProcessRunner(Resolver, _temp.GetPath("data"), Deadline);
        }

        internal CometExecutableResolver Resolver { get; }
        internal CometProcessRunner Runner { get; }
        internal CometProcessLifetime Lifetime { get; private set; } = null!;
        internal int ChildId { get; private set; }
        internal string?[] Pipes { get; private set; } = [];
        internal Descriptor[] Before { get; private set; } = [];

        internal void Start(CometProcessLifetime lifetime)
        {
            lifetime.Start();
            Lifetime = lifetime;
            var process = Field<Process>(lifetime, "<process>P");
            ChildId = process.Id;
            _streams = [Field<StreamWriter>(process, "_standardInput"), Field<StreamReader>(process, "_standardOutput"),
                Field<StreamReader>(process, "_standardError")];
            Pipes = Enumerable.Range(0, 3).Select(fd => new FileInfo($"/proc/{ChildId}/fd/{fd}").LinkTarget).ToArray();
            Assert.All(Pipes, target => Assert.StartsWith("pipe:[", target));
            Assert.Equal(3, Pipes.Distinct().Count());
            Before = PipesInHost();
            Assert.Equal(3, Before.Length);
        }

        internal Descriptor[] PipesInHost() => Snapshot().Where(fd => Pipes.Contains(fd.Target)).ToArray();

        internal void ReleaseChild() => _temp.CreateFile("release-streams", "");

        internal Task WaitForInputAsync() => WaitForFileAsync("streams-input-read");

        internal Task WaitForDiagnosticAsync() => WaitForFileAsync(Path.Combine("data", "comet-errors.log"), nonempty: true);

        private async Task WaitForFileAsync(string name, bool nonempty = false)
        {
            var file = new FileInfo(_temp.GetPath(name));
            using var timeout = new CancellationTokenSource(Deadline);
            while (!file.Exists || (nonempty && file.Length == 0))
            {
                await Task.Delay(10, timeout.Token);
                file.Refresh();
            }
        }

        public void Dispose()
        {
            if (Lifetime is { } lifetime && !lifetime.Exit.IsCompleted)
                lifetime.RequestStop();
            foreach (var stream in _streams)
                stream.Dispose();
            _temp.Dispose();
        }
    }
}
