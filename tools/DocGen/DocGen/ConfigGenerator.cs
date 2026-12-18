// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using System.Reflection;
using Nethermind.Config;
using Spectre.Console;

namespace Nethermind.DocGen;

internal static class ConfigGenerator
{
    internal static void Generate(string path)
    {
        path = Path.Join(path, "docs", "fundamentals");

        IOrderedEnumerable<Type> types = NethermindAssemblies
            .GetExportedTypes()
            .Where(t => t.IsInterface && typeof(IConfig).IsAssignableFrom(t) && t != typeof(IConfig))
            .OrderBy(t => t.Name);
        int keys = 0;

        DocsFile.ReplaceAutogen(Path.Join(path, "configuration.md"), writer =>
        {
            writer.WriteLine($"""
                The options and their defaults below are those of Nethermind {NethermindAssemblies.Version}.

                """);

            foreach (Type type in types)
                keys += WriteMarkdown(writer, type);
        });

        AnsiConsole.MarkupLine($"[green]Documented[/] {keys} configuration options");
    }

    /// <summary>
    /// Gets the options shown in the docs: those with a <see cref="ConfigItemAttribute"/> not hidden from docs,
    /// in categories not hidden from docs.
    /// </summary>
    internal static IReadOnlyList<(PropertyInfo Property, ConfigItemAttribute Attribute)> GetDocumentedItems(Type configType)
    {
        if (configType.GetCustomAttribute<ConfigCategoryAttribute>()?.HiddenFromDocs ?? false)
            return [];

        return configType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(p => (Property: p, Attribute: p.GetCustomAttribute<ConfigItemAttribute>()!))
            .Where(p => p.Attribute is { HiddenFromDocs: false })
            .OrderBy(p => p.Property.Name)
            .ToList();
    }

    private static int WriteMarkdown(StreamWriter file, Type configType)
    {
        IReadOnlyList<(PropertyInfo Property, ConfigItemAttribute Attribute)> items = GetDocumentedItems(configType);

        if (items.Count == 0)
            return 0;

        static (string, string) GetValue(PropertyInfo prop) =>
            prop.PropertyType == typeof(bool) ? ("true|false", "[true|false]") : ("<value>", "<value>");

        string moduleName = configType.Name[1..].Replace("Config", null);

        file.WriteLine($"""
            ### {moduleName}

            """);

        foreach ((PropertyInfo prop, ConfigItemAttribute configAttr) in items)
        {
            string description = MdxText.Escape(configAttr.Description).Replace("\n", "\n  ").TrimEnd(' ');
            string cliAlias = string.IsNullOrWhiteSpace(configAttr.CliOptionAlias)
                ? $"{moduleName}-{prop.Name}"
                : configAttr.CliOptionAlias;
            (string value, string cliValue) = GetValue(prop);

            file.Write($$"""
                - #### `{{moduleName}}.{{prop.Name}}` \{#{{moduleName.ToLowerInvariant()}}-{{prop.Name.ToLowerInvariant()}}\}

                  <Tabs groupId="usage">
                  <TabItem value="cli" label="CLI">
                  ```
                  --{{cliAlias.ToLowerInvariant()}} {{cliValue}}
                  --{{moduleName}}.{{prop.Name}} {{cliValue}}
                  ```
                  </TabItem>
                  <TabItem value="env" label="Environment variable">
                  ```
                  NETHERMIND_{{moduleName.ToUpperInvariant()}}CONFIG_{{prop.Name.ToUpperInvariant()}}={{value}}
                  ```
                  </TabItem>
                  <TabItem value="config" label="Configuration file">
                  ```json
                  {
                    "{{moduleName}}": {
                      "{{prop.Name}}": {{value}}
                    }
                  }
                  ```
                  </TabItem>
                  </Tabs>

                  {{description}}
                """);

            bool startsFromNewLine = WriteAllowedValues(file, prop.PropertyType) || description.EndsWith('\n');

            WriteDefaultValue(file, configAttr, startsFromNewLine);

            file.WriteLine();
            file.WriteLine();
        }

        return items.Count;
    }

    private static bool WriteAllowedValues(StreamWriter file, Type type)
    {
        if (type == typeof(bool))
        {
            file.Write(" Allowed values: `true` `false`.");

            return false;
        }

        if (type.IsEnum)
        {
            file.WriteLine("""


                  Allowed values:
                """);

            FieldInfo[] fields = type.GetFields(BindingFlags.Static | BindingFlags.Public);

            foreach (FieldInfo field in fields)
            {
                DescriptionAttribute? attr = field.GetCustomAttribute<DescriptionAttribute>();
                string? description = string.IsNullOrEmpty(attr?.Description) ? null : $": {MdxText.Escape(attr.Description)}";

                file.WriteLine($"  - `{field.Name}`{description}");
            }

            file.WriteLine();

            return true;
        }

        return false;
    }

    private static void WriteDefaultValue(StreamWriter file, ConfigItemAttribute attr, bool indentAsNewLine)
    {
        if (string.IsNullOrEmpty(attr.DefaultValue))
            return;

        if (attr.DefaultValue.Contains('\n'))
        {
            file.WriteLine($"""

                  Defaults to:

                  {MdxText.Escape(attr.DefaultValue).Replace("\n", "\n  ")}
                """);
        }
        else
        {
            file.Write($"{(indentAsNewLine ? "  " : " ")}Defaults to `{attr.DefaultValue}`.");
        }
    }
}
