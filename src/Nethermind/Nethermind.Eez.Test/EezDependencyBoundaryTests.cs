// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezDependencyBoundaryTests
{
    private const string Eez = "Nethermind.Eez";

    [Test]
    public void Solution_keeps_eez_plugins_decomposable() => Validate(Projects());

    [TestCase("Nethermind.Core", Eez)]
    [TestCase("Nethermind.Eez.Core", "Nethermind.Consensus")]
    [TestCase("Nethermind.Eez.Core", "Nethermind.Eez.Execution")]
    [TestCase("Nethermind.Eez.Prove", Eez)]
    [TestCase("Nethermind.Eez.Execution", Eez)]
    [TestCase("Nethermind.Eez.Rpc", Eez)]
    [TestCase("Nethermind.Eez.Attester", Eez)]
    [TestCase(Eez, "Nethermind.Eez.Rollup0")]
    [TestCase(Eez, "Nethermind.Eez.RollupX")]
    [TestCase("Nethermind.Eez.Rollup0", "Nethermind.Eez.RollupX")]
    [TestCase("Nethermind.LightClient", Eez)]
    [TestCase("Nethermind.LightClient", "Nethermind.Eez.Attester")]
    [TestCase(Eez, "Nethermind.LightClient")]
    [TestCase("Nethermind.Runner", "Nethermind.LightClient")]
    public void Forbidden_reference_is_rejected(string project, string dependency)
    {
        Dictionary<string, string[]> projects = Projects();
        string key = projects.Keys.SingleOrDefault(path => Name(path) == project) ?? $"{project}/{project}.csproj";
        projects[key] = [.. projects.GetValueOrDefault(key, []), $"{dependency}/{dependency}.csproj"];
        Assert.Throws<InvalidDataException>(() => Validate(projects));
    }

    private static void Validate(Dictionary<string, string[]> projects)
    {
        HashSet<string> profiles = projects
            .Where(entry => entry.Value.Any(reference => Name(reference) == Eez))
            .Select(entry => Name(entry.Key))
            .Where(name => name.StartsWith(Eez + ".", StringComparison.Ordinal) && name != "Nethermind.Eez.Test")
            .ToHashSet(StringComparer.Ordinal);
        foreach ((string path, string[] references) in projects)
        {
            string name = Name(path);
            bool eezProject = name.StartsWith(Eez, StringComparison.Ordinal);
            foreach (string dependency in references.Select(Name))
            {
                bool eezDependency = dependency.StartsWith(Eez, StringComparison.Ordinal);
                bool invalid = name == "Nethermind.Eez.Prove" ||
                    name == "Nethermind.Eez.Core" && dependency != "Nethermind.Core" ||
                    (eezProject || name == "Nethermind.Runner") && dependency == "Nethermind.LightClient" ||
                    name == "Nethermind.Eez.Execution" && eezDependency && dependency != "Nethermind.Eez.Core" ||
                    name == "Nethermind.Eez.Rpc" && eezDependency && dependency != "Nethermind.Eez.Execution" ||
                    name == "Nethermind.Eez.Attester" && dependency == Eez ||
                    profiles.Contains(dependency) && (name == Eez || profiles.Contains(name)) ||
                    !eezProject && name != "Nethermind.Runner" && eezDependency &&
                    !(name == "Nethermind.LightClient" && dependency is "Nethermind.Eez.Execution" or "Nethermind.Eez.Rpc") &&
                    !name.Contains(".Test", StringComparison.Ordinal) && !name.Contains("Benchmark", StringComparison.Ordinal);
                if (invalid) throw new InvalidDataException($"Invalid dependency: {name} -> {dependency}.");
            }
        }
    }

    private static Dictionary<string, string[]> Projects()
    {
        DirectoryInfo? root = new(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Nethermind.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null, "Cannot find Nethermind.slnx.");
        return XDocument.Load(Path.Combine(root!.FullName, "Nethermind.slnx")).Descendants("Project")
            .Select(node => Path.GetFullPath(((string)node.Attribute("Path")!).Replace('\\', '/'), root.FullName))
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, path => XDocument.Load(path).Descendants("ProjectReference")
                .Select(node => (string)node.Attribute("Include")!)
                .Select(reference => reference.Contains('$')
                    ? throw new InvalidDataException($"Cannot classify dynamic project reference in {path}.")
                    : reference.Replace('\\', '/'))
                .ToArray(), StringComparer.Ordinal);
    }

    private static string Name(string path) => Path.GetFileNameWithoutExtension(path);
}
