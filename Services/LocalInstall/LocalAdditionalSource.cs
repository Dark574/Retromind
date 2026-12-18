using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Services.LocalInstall;

// A freely selected installer has no archive receipt. Bind the exact current file
// observations, including its recognized parts, and refuse a different selection on retry.
internal sealed record LocalAdditionalSource(string Entry, string Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntryIdentity[]? Identities = null)
{
    internal sealed class Selection(LocalInstallerSource source, string[] names, FileStamp[] stamps) : LocalInstallerLease
    {
        internal LocalInstallerSource Source { get; } = source;
        internal string[] Paths => names;
        internal EntryIdentity[] Identities => stamps.Select(stamp => stamp.Identity).ToArray();
        internal long Bytes => stamps.Aggregate(0L, (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.Size));
        internal string Revision => GogArchiveManifestStore.CheckKey(new { Source.Platform, Names = names, Stamps = stamps });
        internal override string Root => Source.Directory.Path;
        internal override string? ArchiveRoot => null;

        internal override void Verify()
        {
            try
            {
                Source.Verify();
                var (currentNames, currentStamps) = ObserveParts(Source);
                if (!names.SequenceEqual(currentNames) || !stamps.SequenceEqual(currentStamps))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, Source.Path);
            }
            catch (Exception ex) when (ex is IOException and not LocalArchiveException or UnauthorizedAccessException)
            {
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, Source.Path, ex);
            }
        }

        public override void Dispose() { }
    }

    internal static Selection Capture(string path)
    {
        var source = LocalInstallerSource.Inspect(path) ??
            throw new IOException(Get("UnsupportedInstaller", "Select an executable installer for the chosen platform."));
        var (names, stamps) = ObserveParts(source);
        return new(source, names, stamps);
    }

    private static (string[] Names, FileStamp[] Stamps) ObserveParts(LocalInstallerSource source)
    {
        using var directory = new DirectoryHandle(source.Directory.Path, source.Directory.Entry);
        var name = Path.GetFileName(source.Path);
        var members = new List<string> { name };
        if (source.Platform == LocalInstallPlatform.Windows)
        {
            const int limit = 8192;
            var candidates = directory.EnumerateNames().Take(limit + 1).ToArray();
            var matches = InstallerPartNames.MatchCompanions(name, candidates);
            if (candidates.Length > limit || matches.Length > 255 || matches.Any(part => !part.Suggested))
                throw new IOException(Get("AdditionalAmbiguousParts", "The installer parts cannot be assigned uniquely. Register the exact package in the local archive first."));
            if (InstallerPartNames.FirstMissingNumber(name, matches.Select(part => part.Name)) is { } missing)
                throw new IOException(string.Format(Get("AdditionalPartMissing", "Installer part missing: {0}"), missing));
            members.AddRange(matches.Select(part => part.Name));
        }
        var stamps = members.Select(member => directory.ObserveFile(member) ??
            throw new IOException(Get("SourceChanged", "The selected files changed."))).ToArray();
        if (stamps[0] != source.Stamp || stamps.Select(stamp => stamp.Identity).Distinct().Count() != stamps.Length)
            throw new IOException(Get("SourceChanged", "The selected files changed."));
        source.Directory.Verify();
        return ([.. members], stamps);
    }
}
