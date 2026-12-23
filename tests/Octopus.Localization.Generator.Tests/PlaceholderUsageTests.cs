using System.Text.RegularExpressions;
using Octopus.App.Localization;

namespace Octopus.Localization.Generator.Tests;

/// <summary>
/// A text with a <c>{0}</c> that is read with <c>Get</c> reaches the screen with the braces in it. Nothing at compile time
/// says so, and it went unnoticed on a dozen pages, so the sources of the app are read here.
/// </summary>
public sealed partial class PlaceholderUsageTests
{
    /// <summary>Texts whose template is read on purpose, to be filled in by the code that receives it.</summary>
    private static readonly HashSet<string> ReadAsTemplate =
    [
        nameof(AppLangResourceKind.AgentGuiComposerPlaceholder),
        nameof(AppLangResourceKind.AgentGuiComposerPlaceholderModEnter),
        nameof(AppLangResourceKind.AgentGuiComposerHintModEnter),
        nameof(AppLangResourceKind.ExplorerGitFailed),
        nameof(AppLangResourceKind.TerminalExited),
        nameof(AppLangResourceKind.TerminalCollabRecoveryFocusHint),
    ];

    [Fact]
    public void TextsWithPlaceholders_AreFormatted_NotShownAsTheyAre()
    {
        var sources = Path.Combine(FindRepositoryRoot(), "src", "Octopus.App");
        var raw = new List<string>();
        foreach (var file in Directory.EnumerateFiles(sources, "*.*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sources, file).Replace('\\', '/');
            if (Path.GetExtension(file) is not (".cs" or ".awaui")
                || relative.StartsWith("obj/", StringComparison.Ordinal)
                || relative.StartsWith("bin/", StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (Match match in PlainRead().Matches(text))
            {
                var name = match.Groups["key"].Value;
                if (Enum.TryParse<AppLangResourceKind>(name, out var key)
                    && !ReadAsTemplate.Contains(name)
                    && Placeholder().IsMatch(AppLangResources.Get(key, "en-US")))
                {
                    raw.Add($"{relative}:{text.AsSpan(0, match.Index).Count('\n') + 1} {name}");
                }
            }
        }

        Assert.Empty(raw);
    }

    private static string FindRepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Octopus.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new DirectoryNotFoundException("Octopus.slnx was not found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"\b(?:AppLangResources\.Get|L|T)\(\s*AppLangResourceKind\.(?<key>\w+)\s*\)")]
    private static partial Regex PlainRead();

    [GeneratedRegex(@"\{\d")]
    private static partial Regex Placeholder();
}
