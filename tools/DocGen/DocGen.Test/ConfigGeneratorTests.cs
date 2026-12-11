// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using NUnit.Framework;

namespace Nethermind.DocGen.Test;

public class ConfigGeneratorTests
{
    [TestCase(typeof(IShownConfig), new[] { "Described" })]
    [TestCase(typeof(IHiddenConfig), new string[0])]
    public void Documents_the_items_not_hidden_from_docs(Type configType, string[] expected) =>
        Assert.That(ConfigGenerator.GetDocumentedItems(configType).Select(i => i.Property.Name), Is.EqualTo(expected));

    // Not exported, so the generators do not discover them
    private interface IShownConfig : IConfig
    {
        [ConfigItem(Description = "Shown", DefaultValue = "false")]
        bool Described { get; set; }

        [ConfigItem(Description = "Hidden", DefaultValue = "false", HiddenFromDocs = true)]
        bool Hidden { get; set; }

        bool WithoutItem { get; set; }
    }

    [ConfigCategory(HiddenFromDocs = true)]
    private interface IHiddenConfig : IConfig
    {
        [ConfigItem(Description = "In a hidden category", DefaultValue = "false")]
        bool Described { get; set; }
    }
}
