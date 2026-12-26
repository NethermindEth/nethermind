// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using NUnit.Framework;

namespace Nethermind.Core.ZkEvm.Test.Extensions;

/// <summary>
/// Resolves every method the shared and guest-specific substitution files name. ILC applies a substitution only to a
/// method it finds and otherwise keeps the original body, so a renamed member or a stale signature would
/// quietly undo the substitution - <c>ZiskFlag</c> would stay false and ZisK would lose its accelerators
/// without any build noticing.
/// </summary>
public class GuestSubstitutionsTests
{
    private const BindingFlags AnyMethod =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly HashSet<string> NativeAotOnlyCoreLibTypes = ["System.RuntimeExceptionHelpers"];

    private static IEnumerable<TestCaseData> SubstitutedMethods()
    {
        foreach (string guest in new[] { "Guest", "ZiskGuest", "Sp1Guest", "OpenVMGuest", "AirbenderGuest", "AirbenderSha256Tree" })
        {
            XDocument document = XDocument.Load(Path.Combine(TestContext.CurrentContext.TestDirectory, $"{guest}.substitutions.xml"));
            foreach (XElement assembly in document.Root!.Elements("assembly"))
            {
                foreach (XElement type in assembly.Elements("type"))
                {
                    foreach (XElement method in type.Elements("method"))
                    {
                        string assemblyName = (string)assembly.Attribute("fullname")!;
                        string typeName = (string)type.Attribute("fullname")!;
                        string signature = (string)method.Attribute("signature")!;
                        yield return new TestCaseData(assemblyName, typeName, signature).SetName($"{guest} {typeName} {signature}");
                    }
                }
            }
        }
    }

    [TestCaseSource(nameof(SubstitutedMethods))]
    public void Substitution_names_an_existing_method(string assemblyName, string typeName, string signature)
    {
        // A missing assembly throws here; reference its project from this one.
        Assembly assembly = Assembly.Load(assemblyName);

        Type? type = assembly.GetType(typeName);
        if (type is null && assemblyName == "System.Private.CoreLib" && NativeAotOnlyCoreLibTypes.Contains(typeName))
        {
            Assert.Ignore($"{typeName} is NativeAOT-only, so the host's CoreLib cannot resolve it");
        }

        Assert.That(type, Is.Not.Null, $"{typeName} is not in {assemblyName}");

        // "ReturnType Name(ParamType,ParamType)", with full type names and '/' for nesting, as ILLink writes them.
        int space = signature.IndexOf(' ');
        int open = signature.IndexOf('(');
        string returnType = signature[..space];
        string name = signature[(space + 1)..open];
        string[] parameters = signature[(open + 1)..^1].Split(',', StringSplitOptions.RemoveEmptyEntries);

        bool found = type!.GetMethods(AnyMethod).Any(m =>
            m.Name == name
            && IlLinkName(m.ReturnType) == returnType
            && m.GetParameters().Select(p => IlLinkName(p.ParameterType)).SequenceEqual(parameters));

        Assert.That(found, Is.True, $"{typeName} has no method {signature}");
    }

    private static string? IlLinkName(Type type) => type.FullName?.Replace('+', '/');
}
