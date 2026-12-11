using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    private sealed partial class Scan
    {
        private static ILookup<string, GogArchiveAssignment> RegisteredImportScopes(GogArchiveManifestSnapshot manifest) =>
            manifest.Assignments.ToLookup(assignment => assignment.RelativePath, FileSystemPathIdentity.Comparer);

        private GogArchiveAssignment? RegisteredImportBase(IEnumerable<Folder> ancestors,
            ILookup<string, GogArchiveAssignment> scopes)
        {
            var nearest = ancestors.Select(folder => scopes[folder.RelativePath]).FirstOrDefault(group => group.Any());
            return nearest?.Where(entry => entry.BaseProductId == null).Take(2).ToArray() is [var assignment] &&
                nearest.All(entry => (entry.BaseProductId ?? entry.ProductId) == assignment.ProductId) &&
                !_unclearParents.Contains(assignment.ProductId) &&
                _products.GetValueOrDefault(assignment.ProductId) is { HasKnownTitle: true, BaseProductId: null }
                ? assignment : null;
        }

        private ILookup<(string Base, string Name), string> RegisteredDlcInstallerNames(ILookup<string, GogArchiveAssignment> scopes)
        {
            var assignments = scopes.SelectMany(group => group).Where(assignment => assignment.BaseProductId == null)
                .ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
            return _products.Values.Where(product => product is { HasKnownTitle: true, BaseProductId: not null } &&
                    !_unclearParents.Contains(product.Id) && assignments.ContainsKey(product.BaseProductId))
                .SelectMany(product => DlcInstallerNames(product, assignments[product.BaseProductId!])
                    .Select(name => (Base: product.BaseProductId!, Name: name, product.Id)))
                .ToLookup(item => (item.Base, item.Name), item => item.Id);
        }

        private IEnumerable<string> DlcInstallerNames(GogArchiveProduct product, GogArchiveAssignment assignment)
        {
            var parent = _products[assignment.ProductId].Title;
            var colon = parent.IndexOf(':');
            var familyNames = new[] { parent, assignment.ProductTitle ?? parent, Path.GetFileName(assignment.RelativePath),
                colon > 0 ? parent[..colon] : parent, colon > 0 ? parent[(colon + 1)..] : parent }
                .Select(DlcName).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var spelling in new[] { product.Title, GogArchiveImportNames.WithApostropheSeparators(product.Title) })
            {
                var name = RemoveDlcSuffix(DlcName(spelling));
                if (name.Length == 0)
                    continue;
                yield return name;
                var family = familyNames.Where(prefix => name.StartsWith(prefix + " ", StringComparison.Ordinal))
                    .OrderByDescending(prefix => prefix.Length).FirstOrDefault();
                var subtitle = family == null ? name : name[(family.Length + 1)..];
                // GOG's catalogue may include a descriptive package label absent from the installer title.
                foreach (var prefix in new[] { "contract ", "expansion ", "day 1 unlock " })
                    if (subtitle.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        subtitle = subtitle[prefix.Length..];
                        break;
                    }
                foreach (var prefix in familyNames)
                {
                    yield return prefix + " " + subtitle;
                    if (subtitle.StartsWith("the ", StringComparison.Ordinal))
                        yield return prefix + " " + subtitle[4..];
                    if (subtitle.EndsWith(" story pack", StringComparison.Ordinal) && subtitle[..^11].Contains(' '))
                        yield return prefix + " " + subtitle[..^11];
                }
            }
        }

        private static string DlcName(string value) => GogArchiveImportNames.Title(string.Concat(value.Normalize(NormalizationForm.FormD)
            .Where(character => char.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)));

        private static string RemoveDlcSuffix(string title) => title.EndsWith(" dlc", StringComparison.Ordinal) ? title[..^4] : title;

        private static string[] MatchRegisteredDlc(GogArchiveAssignment? parent, GogArchiveImportNames.InstallerTitles? installerName,
            ILookup<(string Base, string Name), string> names)
        {
            if (parent == null || installerName is not { CanSupportAssignment: true })
                return [];
            return installerName.Stems.SelectMany(stem => names[(parent.ProductId, RemoveDlcSuffix(DlcName(stem)))])
                .Distinct(StringComparer.Ordinal).ToArray();
        }
    }
}
