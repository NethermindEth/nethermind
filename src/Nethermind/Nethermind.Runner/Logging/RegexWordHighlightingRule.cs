// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NLog.Targets;

namespace Nethermind.Runner.Logging;

/// <summary>
/// A console word-highlighting rule that colors the matches of a regular expression, as <c>regex</c> on
/// <c>highlight-word</c> did before NLog 6.
/// </summary>
/// <remarks>
/// Keeps the NLog 5 semantics, which <c>ConsoleWordHighlightingRuleRegex</c> from NLog.RegEx does not:
/// <see cref="ConsoleWordHighlightingRule.WholeWords"/> wraps the pattern in <c>\b</c>, and
/// <see cref="ConsoleWordHighlightingRule.IgnoreCase"/> makes it case-insensitive.
/// </remarks>
internal sealed class RegexWordHighlightingRule : ConsoleWordHighlightingRule
{
    private readonly Regex _regex;

    /// <param name="pattern">The regular expression to color the matches of.</param>
    /// <param name="parsed">The rule NLog parsed from the same <c>highlight-word</c>, whose colors, condition and options are kept.</param>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is not a valid regular expression.</exception>
    public RegexWordHighlightingRule(string pattern, ConsoleWordHighlightingRule parsed)
    {
        ForegroundColor = parsed.ForegroundColor;
        BackgroundColor = parsed.BackgroundColor;
        Condition = parsed.Condition;
        WholeWords = parsed.WholeWords;
        IgnoreCase = parsed.IgnoreCase;
        _regex = new Regex(WholeWords ? $@"\b{pattern}\b" : pattern, IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
    }

    /// <inheritdoc/>
    protected override IEnumerable<KeyValuePair<int, int>>? GetWordsForHighlighting(string haystack)
    {
        Match match = _regex.Match(haystack);
        return match.Success ? EnumerateMatches(match) : null;
    }

    private static IEnumerable<KeyValuePair<int, int>> EnumerateMatches(Match match)
    {
        for (; match.Success; match = match.NextMatch())
            yield return new KeyValuePair<int, int>(match.Index, match.Length);
    }
}
