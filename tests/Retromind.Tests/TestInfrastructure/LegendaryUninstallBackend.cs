using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services.Stores.Epic.Legendary;

namespace Retromind.Tests.TestInfrastructure;

/// <summary>Simulates the CLI and writes the local registration used by the production preflight.</summary>
internal sealed class LegendaryUninstallBackend : ILegendaryCliProcessRunner
{
    private sealed record Installation(
        [property: JsonPropertyName("app_name")] string Name,
        [property: JsonPropertyName("install_path")] string Path,
        [property: JsonPropertyName("is_dlc")] bool IsDlc)
    {
        public string version => "1.0";
        public string platform => "Windows";
    }

    private readonly Dictionary<string, Installation> _installations = new(StringComparer.Ordinal);
    private string? _lastRemoved;

    public string ConfigDirectory { get; }
    internal IEnumerable<string> Installed => _installations.Keys;
    internal List<string> UninstallAttempts { get; } = [];
    internal List<LegendaryCliCommand> Commands { get; } = [];
    internal bool FailMain { get; init; }
    internal bool KeepMainRegistered { get; init; }
    internal bool KeepMainFiles { get; init; }
    internal bool FailVerification { get; init; }
    internal string? MainUninstallOutput { get; init; }
    internal Action? AfterMainConfirmation { get; init; }
    internal Action? AfterDlcConfirmation { get; init; }
    internal Action? AfterCommand { get; init; }
    internal bool InterruptCommand { get; init; }
    internal Action<LegendaryCliCommand>? CommandReceived { get; set; }
    internal string Version { get; init; } = "0.21.1";
    internal bool ReturnFalseEmptyRegistration { get; init; }
    internal string? FailDlc { get; init; }

    internal LegendaryUninstallBackend(TemporaryDirectory root, string installPath, bool withDlc = false)
    {
        ConfigDirectory = root.CreateDirectory("legendary");
        Directory.CreateDirectory(Path.Combine(ConfigDirectory, "metadata"));
        Directory.CreateDirectory(Path.Combine(ConfigDirectory, "manifests"));
        Add("ExampleGame", installPath, isDlc: false, "managed-game.dat");
        if (withDlc)
            Add("ExampleDlc", installPath, isDlc: true, "managed-dlc.dat");
    }

    internal void Add(string name, string path, bool isDlc, params string[] files)
    {
        _installations.Add(name, new Installation(name, path, isDlc));
        var metadata = JsonSerializer.Serialize(new
        {
            app_name = name,
            metadata = isDlc
                ? (object)new { id = name, mainGameItem = new { id = "base-catalog-id" } }
                : new { id = "base-catalog-id" }
        });
        File.WriteAllText(Path.Combine(ConfigDirectory, "metadata", $"{name}.json"), metadata);
        WriteManifest(name, files);
        WriteRegistry();
    }

    internal void ChangeInstallPath(string name, string path)
    {
        _installations[name] = _installations[name] with { Path = path };
        WriteRegistry();
    }

    internal void ChangeDlcFlag(string name, bool isDlc)
    {
        _installations[name] = _installations[name] with { IsDlc = isDlc };
        WriteRegistry();
    }

    internal void WriteManifest(string name, params string[] files) =>
        File.WriteAllText(ManifestPath(name), JsonSerializer.Serialize(files.Select(file =>
            new { filename = file, install_tags = Array.Empty<string>() })));

    private string ManifestPath(string name) => Path.Combine(ConfigDirectory, "manifests", $"{name}_Windows_1.0.manifest");

    private void WriteRegistry() =>
        File.WriteAllText(Path.Combine(ConfigDirectory, "installed.json"), JsonSerializer.Serialize(_installations));

    public Task<LegendaryCliResult> RunAsync(LegendaryCliCommand command, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Commands.Add(command);
        CommandReceived?.Invoke(command);
        switch (command.Arguments[0])
        {
            case "--version":
                return Response($"legendary version \"{Version}\", codename \"Fixture\"");
            case "list-installed":
                if (_lastRemoved != null)
                {
                    if (FailVerification)
                        throw new IOException("Backend unavailable");
                    if (_lastRemoved == "ExampleGame") AfterMainConfirmation?.Invoke();
                    else AfterDlcConfirmation?.Invoke();
                    _lastRemoved = null;
                }
                return Response(ReturnFalseEmptyRegistration ? "[]" : JsonSerializer.Serialize(_installations.Values));
            case "list-files":
                return Response(File.ReadAllText(command.Arguments[2]));
            case "--yes":
                var app = command.Arguments[2];
                UninstallAttempts.Add(app);
                if (FailMain && app == "ExampleGame" || FailDlc == app)
                    return Task.FromResult(new LegendaryCliResult(1, "", "unlabeled-credential"));

                var game = _installations[app];
                if (!(app == "ExampleGame" && KeepMainFiles))
                {
                    using var manifest = JsonDocument.Parse(File.ReadAllText(ManifestPath(app)));
                    foreach (var entry in manifest.RootElement.EnumerateArray())
                    {
                        var name = entry.GetProperty("filename").GetString()!;
                        if (Path.GetFileName(name) == name && name is not ("." or ".."))
                            File.Delete(Path.Combine(game.Path, name));
                    }
                }
                if (!(app == "ExampleGame" && KeepMainRegistered))
                {
                    _installations.Remove(app);
                    WriteRegistry();
                    _lastRemoved = app;
                }
                var logLine = app == "ExampleGame" ? MainUninstallOutput : null;
                if (logLine != null)
                    command.OutputReceived?.Invoke(logLine);
                AfterCommand?.Invoke();
                if (InterruptCommand)
                    ct.ThrowIfCancellationRequested();
                return Task.FromResult(new LegendaryCliResult(0, "", logLine ?? ""));
            default:
                throw new InvalidOperationException($"Unexpected backend command '{command.Arguments[0]}'.");
        }

        static Task<LegendaryCliResult> Response(string output) => Task.FromResult(new LegendaryCliResult(0, output, ""));
    }
}
