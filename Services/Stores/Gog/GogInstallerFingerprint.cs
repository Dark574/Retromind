using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Retromind.Services.Stores.Gog;

internal static class GogInstallerFingerprint
{
    internal static string NormalizeVersion(string? version)
        => string.IsNullOrWhiteSpace(version) ? string.Empty : version.Trim();

    internal static string BuildSignature(GogInstallerPackage package)
    {
        var files = package.Files.OrderBy(file => file.FileName, StringComparer.Ordinal)
            .Select(file => new { file.FileName, Size = file.ExpectedSize, Md5 = file.Checksum?.Md5 })
            .ToArray();
        return "gog-v2:" + Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            package.GameId,
            package.Platform,
            Language = package.Language?.Trim().ToLowerInvariant(),
            Files = files
        }));
    }

    internal static bool HasProviderIdentity(GogInstallerPackage package) =>
        package.Files.Count > 0 && package.Files.All(file => file.Checksum?.Md5 != null);

    internal static string BuildLegacySignature(GogInstallerPackage package)
    {
        var builder = new StringBuilder();
        foreach (var file in package.Files
                     .OrderBy(file => file.FileName ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(file.FileName?.Trim() ?? string.Empty);
            builder.Append('|');
            builder.Append(file.Size?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            builder.Append('\n');
        }

        var payload = builder.ToString();
        if (payload.Length == 0)
            return string.Empty;

        return Hash(Encoding.UTF8.GetBytes(payload));
    }

    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
}
