// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

static partial class ScriptVersion
{
    internal static string Root()
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(AppContext.GetData("EntryPointFilePath") as string) ?? Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "version.cs"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Run from the repository or one of its subdirectories.");
    }

    private const string Prefix = "VersionPrefix";
    private const string Suffix = "VersionSuffix";

    private static XDocument Load(string file, out Encoding encoding, out bool hasBom)
    {
        using var stream = File.OpenRead(file);
        Span<byte> header = stackalloc byte[4];
        var length = stream.ReadAtLeast(header, header.Length, false);
        stream.Position = 0;
        using var reader = new XmlTextReader(stream) { DtdProcessing = DtdProcessing.Prohibit, Normalization = true };
        reader.Read();
        encoding = reader.Encoding!;
        hasBom = !encoding.Preamble.IsEmpty && header[..length].StartsWith(encoding.Preamble);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static string? NonLfLineEnding(string file, Encoding encoding)
    {
        using var reader = new StreamReader(file, encoding);
        for (int character; (character = reader.Read()) >= 0;)
        {
            if (character == '\n') break;
            if (character == '\r') return reader.Peek() == '\n' ? "\r\n" : "\r";
        }
        return null;
    }

    private static IEnumerable<(XElement Element, bool Conditional)> Properties(XDocument document, string name)
    {
        if (document.Root is not { } project || project.Name.LocalName != "Project" ||
            project.Name.NamespaceName is not ("" or "http://schemas.microsoft.com/developer/msbuild/2003")) yield break;
        var ns = project.Name.Namespace;
        var property = ns + name;
        foreach (var group in project.Descendants(ns + "PropertyGroup"))
        {
            // Evaluation-time groups sit under the project or a (nested) Choose branch of it. Target groups run
            // later, and ProjectExtensions holds tool data that MSBuild does not evaluate.
            var parent = group.Parent;
            var inChoose = parent != project;
            while (parent is not null && (parent.Name == ns + "When" || parent.Name == ns + "Otherwise") &&
                parent.Parent is { } choose && choose.Name == ns + "Choose")
                parent = choose.Parent;
            if (parent != project) continue;
            var conditional = inChoose || group.Attribute("Condition") is not null;
            foreach (var element in group.Elements(property))
                yield return (element, conditional || element.Attribute("Condition") is not null);
        }
    }

    private static string? PropertyValue(XDocument document, string file, string name, bool requireUnconditional)
    {
        // The workflows need one literal value and cannot evaluate MSBuild conditions.
        string? value = null;
        var unconditional = false;
        foreach (var (element, conditional) in Properties(document, name))
        {
            if (element.HasElements) throw new InvalidOperationException($"error: '{file}' declares a non-text <{name}>");
            var candidate = element.Value;
            if (value is not null && value != candidate)
                throw new InvalidOperationException($"error: '{file}' declares conflicting <{name}> values");
            value = candidate;
            unconditional |= !conditional;
        }
        // Matching conditional declarations cannot change an unconditional value, but alone they may not apply.
        if (requireUnconditional && value is not null && !unconditional)
            throw new InvalidOperationException($"error: '{file}' declares <{name}> only under MSBuild conditions");
        return value;
    }

    internal static string BumpPrefix(string file, string version)
    {
        var document = Load(file, out var encoding, out var hasBom);
        var current = PropertyValue(document, file, Prefix, requireUnconditional: false) ??
            throw new InvalidOperationException($"error: '{file}' declares no <{Prefix}>");
        if (current == version) return current;
        if (current.AsSpan().ContainsAny('\r', '\n'))
            throw new InvalidOperationException($"error: '{file}' produced an unusable multiline <{Prefix}>");

        foreach (var (element, _) in Properties(document, Prefix))
        {
            // Replace text content without removing comments or processing instructions.
            XText? firstText = null;
            for (var node = element.FirstNode; node is not null;)
            {
                var next = node.NextNode;
                if (node is XText text)
                {
                    if (firstText is null) firstText = text;
                    else text.Remove();
                }
                node = next;
            }
            if (firstText is null) element.AddFirst(new XText(version));
            else firstText.Value = version;
        }

        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Encoding = encoding,
            OmitXmlDeclaration = document.Declaration is null,
            NewLineHandling = NewLineHandling.Entitize
        }))
            document.Save(writer);

        // The reader normalizes physical line endings. Restore the file's style after
        // serialization so character references stay escaped and retain their meaning.
        ReadOnlySpan<byte> content = output.GetBuffer().AsSpan(encoding.Preamble.Length, (int)output.Length - encoding.Preamble.Length);
        if (NonLfLineEnding(file, encoding) is { } lineEnding)
            content = encoding.GetBytes(encoding.GetString(content).Replace("\n", lineEnding, StringComparison.Ordinal));

        using var stream = File.Create(file);
        if (hasBom) stream.Write(encoding.Preamble);
        stream.Write(content);
        return current;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z")]
    private static partial Regex ValidVersion();

    internal static string Read(string file)
    {
        if (!File.Exists(file)) throw new InvalidOperationException($"error: '{file}' does not exist");
        var document = Load(file, out _, out _);
        var prefix = PropertyValue(document, file, Prefix, requireUnconditional: true);
        if (string.IsNullOrEmpty(prefix)) throw new InvalidOperationException($"error: '{file}' declares no <{Prefix}>");
        var suffix = PropertyValue(document, file, Suffix, requireUnconditional: true);
        var version = string.IsNullOrEmpty(suffix) ? prefix : $"{prefix}-{suffix}";
        if (!ValidVersion().IsMatch(version))
            throw new InvalidOperationException($"error: '{file}' produced an unusable version: {version}");
        return version;
    }
}
