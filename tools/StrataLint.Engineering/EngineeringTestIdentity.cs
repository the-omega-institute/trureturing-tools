namespace StrataLint.Engineering;

internal static class EngineeringTestIdentity
{
    internal static string[] RequiredAssemblies(EngineeringProjectManifest manifest, string target, bool filtered)
    {
        var projects = manifest.Projects;
        if (projects.Where(project => project.IsTest).GroupBy(project => project.Assembly, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() != 1))
            throw new InvalidDataException("duplicate registered test assembly identity");
        if (projects.Where(project => project.IsTest).GroupBy(project => project.TestPartition, StringComparer.Ordinal)
            .Any(group => group.Count() != 1))
            throw new InvalidDataException("duplicate registered test partition");
        if (target == "tools/StrataLint.sln")
        {
            foreach (var product in projects.Where(project => project.Role == "production"))
            {
                if (!projects.Any(test => test.Role == "owned-test" && MatchesOwner(product, test.Assembly, test.Owner!))
                    && !manifest.ExternalOwnedTests.Any(test => MatchesOwner(product, test.Assembly, test.Owner)))
                    throw new InvalidDataException($"missing owned test registration: {product.Path}: {product.OwnedTestAssembly}");
            }

            var owners = OwnerAssemblies(projects, manifest.ExternalOwnedTests);
            if (owners.Length == 0) throw new InvalidDataException("list-test-owner-assemblies derived zero owner assemblies");
            return filtered ? [] : owners;
        }
        var external = manifest.ExternalOwnedTests.SingleOrDefault(test => test.Path == target);
        if (external is not null) return [external.Assembly];

        var selected = projects.SingleOrDefault(project => project.Path == target);
        if (selected is null || !selected.IsTest)
            throw new InvalidDataException("test target is not a registered test project: " + target);
        return [selected.Assembly];
    }

    internal static bool MatchesOwner(EngineeringProjectDeclaration product, string testAssembly, EngineeringProjectOwner owner) =>
        owner.Path == product.Path
        && StringComparer.OrdinalIgnoreCase.Equals(owner.Assembly, product.Assembly)
        && StringComparer.OrdinalIgnoreCase.Equals(testAssembly, product.OwnedTestAssembly);

    internal static string[] OwnerAssemblies(IEnumerable<EngineeringProjectDeclaration> projects,
        IEnumerable<EngineeringExternalOwnedTest>? externalTests = null) =>
        projects.Where(project => project.Role == "owned-test").Select(project => project.Assembly)
            .Concat((externalTests ?? []).Select(test => test.Assembly))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
