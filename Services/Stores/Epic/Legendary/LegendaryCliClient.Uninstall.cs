using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Epic.Legendary;

internal enum LegendaryRegistrationState { Removed, StillRegistered, Unknown }

internal sealed record LegendaryUninstallStep(LegendaryRegistrationState Registration, bool Cancelled,
    bool BackendFailed, bool InterruptedDuringCommand);

internal sealed partial class LegendaryCliClient
{
    internal string GetLocalUninstallConfigDirectory() => _processRunner.ConfigDirectory ??
        throw new IOException("The local Legendary registration is not available.");

    internal async Task<bool> IsSupportedUninstallVersionAsync(CancellationToken ct)
    {
        var result = await ExecuteAsync(new LegendaryCliCommand("uninstall compatibility check", ["--version"],
            StatusTimeout, IncludeErrorDetails: false), ct).ConfigureAwait(false);
        // The file-removal and local metadata contracts are validated against this release.
        return result.StandardOutput.Trim().StartsWith("legendary version \"0.21.1\",", StringComparison.Ordinal);
    }

    internal async Task<Dictionary<string, LegendaryUninstallRegistration>> GetUninstallRegistryAsync(CancellationToken ct)
    {
        var config = GetLocalUninstallConfigDirectory();
        var before = LegendaryUninstallData.ReadRegistry(config);
        var result = await ExecuteAsync(new LegendaryCliCommand("uninstall registration check",
            ["list-installed", "--json"], StatusTimeout, IncludeErrorDetails: false,
            UseExactAppConfiguration: true), ct).ConfigureAwait(false);

        // list-installed can report [] if installed.json could not be loaded. Require a
        // readable, consistent local database before interpreting absence as deregistration.
        var installed = LegendaryUninstallData.ReadRegistry(config);
        if (before.Count != installed.Count || before.Values.Any(entry =>
                !installed.TryGetValue(entry.AppName, out var current) || !entry.Matches(current)))
            throw new JsonException("The local Legendary registration changed during verification.");
        using var document = JsonDocument.Parse(result.StandardOutput);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in document.RootElement.EnumerateArray())
        {
            var entry = LegendaryUninstallData.ReadRegistration(value);
            if (!seen.Add(entry.AppName) || !installed.TryGetValue(entry.AppName, out var current) || !current.Matches(entry))
                throw new JsonException("Legendary reported inconsistent installation registrations.");
        }
        if (seen.Count != installed.Count)
            throw new JsonException("Legendary did not report all local installation registrations.");
        return installed;
    }

    internal async Task<string[]> ReadUninstallManifestAsync(LegendaryUninstallRegistration registration,
        LegendaryUninstallManifest manifest, CancellationToken ct)
    {
        var result = await ExecuteAsync(new LegendaryCliCommand("installed manifest inspection",
            ["list-files", "--manifest", manifest.Path, "--json"], LibraryTimeout,
            IncludeErrorDetails: false, UseExactAppConfiguration: true), ct).ConfigureAwait(false);
        if (result.StandardError.Contains("File names will be obfuscated", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Legendary could not read the file names in the installed manifest.");

        using var document = JsonDocument.Parse(result.StandardOutput);
        var files = new List<string>();
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var relativePath = LegendaryUninstallData.RequiredString(entry, "filename");
            EpicUninstallTree.VerifyManifestPath(relativePath);
            var tags = LegendaryUninstallData.ReadTags(entry.GetProperty("install_tags"));
            if (tags.Count == 0 || tags.Overlaps(registration.InstallTags))
                files.Add(relativePath);
        }
        return files.ToArray();
    }

    internal async Task<LegendaryUninstallStep> RunValidatedUninstallAsync(LegendaryUninstallRegistration planned,
        IReadOnlyList<string> manifestFiles, IReadOnlySet<string> missingBeforeStep, Action<string>? outputReceived,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cancelled = false;
        var failed = false;
        try
        {
            var result = await _processRunner.RunAsync(new LegendaryCliCommand("game uninstallation",
                ["--yes", "uninstall", planned.AppName, "--skip-uninstaller"], Timeout.InfiniteTimeSpan,
                outputReceived, IncludeErrorDetails: false, UseExactAppConfiguration: true), ct).ConfigureAwait(false);
            failed = result.ExitCode != 0 || ReportsFileFailure(result, planned.InstallPath, manifestFiles, missingBeforeStep);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or LegendaryCliException or UnauthorizedAccessException)
        {
            failed = true;
        }

        // A cancelled or failed process can already have committed installed.json. The
        // recovery query is independently bounded and does not inherit the UI token.
        using var verification = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        LegendaryRegistrationState registration;
        try
        {
            var registry = await GetUninstallRegistryAsync(verification.Token).WaitAsync(verification.Token).ConfigureAwait(false);
            registration = !registry.TryGetValue(planned.AppName, out var current) ? LegendaryRegistrationState.Removed
                : planned.Matches(current) ? LegendaryRegistrationState.StillRegistered
                : LegendaryRegistrationState.Unknown;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or LegendaryCliException or
                                      UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            registration = LegendaryRegistrationState.Unknown;
        }
        return new LegendaryUninstallStep(registration, cancelled || ct.IsCancellationRequested, failed, cancelled);
    }

    private static bool ReportsFileFailure(LegendaryCliResult result, string installPath,
        IReadOnlyList<string> manifestFiles, IReadOnlySet<string> missingBeforeStep)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifestFiles)
        {
            for (var parent = Path.GetDirectoryName(file); !string.IsNullOrEmpty(parent) && directories.Add(parent);
                 parent = Path.GetDirectoryName(parent)) { }
        }

        var knownFileListError = false;
        var fileListSummary = false;
        var expectedSummary = $"[Core] ERROR: Deleting \"{installPath}\" failed, please remove manually.";
        foreach (var line in (result.StandardError + "\n" + result.StandardOutput).Split('\n'))
        {
            var message = line.TrimEnd('\r');
            if (message == expectedSummary)
            {
                fileListSummary = true;
                continue;
            }

            var missing = MissingUninstallFileDiagnostic().Match(message);
            if (missing.Success && missingBeforeStep.Contains(missing.Groups["path"].Value))
            {
                knownFileListError = true;
                continue;
            }

            // A directory can legitimately contain a mod. Independent inventory checks still
            // require all manifest files to be absent before treating this step as complete.
            var nonEmpty = NonEmptyUninstallDirectoryDiagnostic().Match(message);
            if (nonEmpty.Success && directories.Contains(nonEmpty.Groups["path"].Value))
            {
                knownFileListError = true;
                continue;
            }
            if (NonEmptyUninstallRootDiagnostic().IsMatch(message))
                continue;

            if (message.Length != 0 && !UninstallInformationDiagnostic().IsMatch(message))
                return true;
        }
        return fileListSummary && !knownFileListError;
    }

    // Legendary 0.21.1 prints Python's exception repr. Match the error type and errno
    // without requiring English strerror text from the host locale.
    private const string PythonErrorText = """(?:'(?:[^'\\]|\\.)*'|"(?:[^"\\]|\\.)*")""";

    [GeneratedRegex(@"^\[LFS Utils\] ERROR: Failed deleting file (?<path>.+) with FileNotFoundError\(2, " + PythonErrorText + @"\)$")]
    private static partial Regex MissingUninstallFileDiagnostic();

    [GeneratedRegex("""^\[LFS Utils\] ERROR: Failed removing directory "(?<path>.+)" with OSError\(39, """ + PythonErrorText + @"\)$")]
    private static partial Regex NonEmptyUninstallDirectoryDiagnostic();

    [GeneratedRegex(@"^\[LFS Utils\] ERROR: Removing game directory failed with OSError\(39, " + PythonErrorText + @"\)$")]
    private static partial Regex NonEmptyUninstallRootDiagnostic();

    [GeneratedRegex(@"^\[[^\]\r\n]+\] (?:INFO|DEBUG): ")]
    private static partial Regex UninstallInformationDiagnostic();
}
