using System.Collections.Generic;
using System.Linq;

namespace Retromind.Services.Stores.Gog;

// For repeated read-only membership checks against one manifest snapshot.
internal sealed class GogArchiveInstallerBindingIndex(GogArchiveManifestSnapshot manifest)
{
    private readonly ILookup<GogArchiveInstallerReference, string> _owners = manifest.Assignments
        .SelectMany(assignment => assignment.BoundInstallers.Select(reference => (reference, assignment.ProductId)))
        .ToLookup(binding => binding.reference, binding => binding.ProductId);

    internal bool Includes(GogArchiveAssignment assignment, string source, IEnumerable<string> names)
    {
        if (!GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, source))
            return false;

        var included = assignment.HasDirectoryScope;
        foreach (var name in names)
        {
            var reference = new GogArchiveInstallerReference(source, name);
            foreach (var owner in _owners[reference])
                if (owner != assignment.ProductId)
                    return false;

            if (!included && assignment.BoundInstallers.Contains(reference))
                included = true;
        }
        return included;
    }
}
