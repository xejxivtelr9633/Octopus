using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public class AgentExecutablesTests
{
    [Fact]
    public void Recognizes_bare_absolute_and_windows_spellings()
    {
        var claude = Builtins.Get("claude");
        Assert.True(AgentExecutables.IsRecognized(claude, "claude"));
        Assert.True(AgentExecutables.IsRecognized(claude, "/opt/homebrew/bin/claude"));
        Assert.True(AgentExecutables.IsRecognized(claude, @"C:\Users\me\AppData\Roaming\npm\claude.cmd"));
        Assert.True(AgentExecutables.IsRecognized(claude, @"C:\Program Files\Claude\claude.exe"));
        Assert.True(AgentExecutables.IsRecognized(claude, "CLAUDE"));

        var cursor = Builtins.Get("cursor");
        Assert.True(AgentExecutables.IsRecognized(cursor, "/fixture/cursor-agent"));
        Assert.True(AgentExecutables.IsRecognized(cursor, @"C:\tools\cursor-agent.cmd"));
    }

    [Fact]
    public void Rejects_unrelated_commands_and_unrecognized_extensions()
    {
        var claude = Builtins.Get("claude");
        Assert.False(AgentExecutables.IsRecognized(claude, null));
        Assert.False(AgentExecutables.IsRecognized(claude, ""));
        Assert.False(AgentExecutables.IsRecognized(claude, "   "));
        Assert.False(AgentExecutables.IsRecognized(claude, "/usr/bin/true"));
        Assert.False(AgentExecutables.IsRecognized(claude, "my-claude"));
        Assert.False(AgentExecutables.IsRecognized(claude, "/opt/bin/claude.sh"));
        Assert.False(AgentExecutables.IsRecognized(claude, "/usr/bin/env"));
        Assert.False(AgentExecutables.IsRecognized(null, "claude"));
    }

    [Fact]
    public void Same_file_requires_a_path_and_resolves_links()
    {
        using var dir = new TempDir();
        var tool = Path.Combine(dir.Path, "tool");
        File.WriteAllText(tool, "");
        var other = Path.Combine(dir.Path, "other");
        File.WriteAllText(other, "");

        Assert.True(AgentExecutables.IsSameExecutable(tool, tool));
        Assert.True(AgentExecutables.IsSameExecutable(tool, Path.Combine(dir.Path, ".", "tool")));
        Assert.False(AgentExecutables.IsSameExecutable(tool, other));
        Assert.False(AgentExecutables.IsSameExecutable(tool, "tool"));
        Assert.False(AgentExecutables.IsSameExecutable(null, tool));
        Assert.False(AgentExecutables.IsSameExecutable(tool, null));

        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(dir.Path, "tool-link");
            File.CreateSymbolicLink(link, tool);
            Assert.True(AgentExecutables.IsSameExecutable(link, tool));
            Assert.True(AgentExecutables.IsSameExecutable(tool, link));
        }
    }

    [Fact]
    public void Bare_names_exclude_paths()
    {
        Assert.True(AgentExecutables.IsBareName("tool"));
        Assert.False(AgentExecutables.IsBareName("./tool"));
        Assert.False(AgentExecutables.IsBareName("bin/tool"));
        Assert.False(AgentExecutables.IsBareName(@"C:\bin\tool.exe"));
        Assert.False(AgentExecutables.IsBareName(" "));
        Assert.False(AgentExecutables.IsBareName(null));
    }

    [Fact]
    public void Launch_path_uses_the_child_path_and_working_directory()
    {
        using var dir = new TempDir();
        var first = Directory.CreateDirectory(Path.Combine(dir.Path, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(dir.Path, "second")).FullName;
        var script = Path.Combine(first, "tool");
        File.WriteAllText(script, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var other = Path.Combine(second, "tool");
        File.WriteAllText(other, "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(other, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var env = new Dictionary<string, string> { ["PATH"] = first + Path.PathSeparator + second };
        Assert.Equal(script, AgentExecutables.ResolveLaunchExecutable("tool", second, env));
        Assert.Equal(other, AgentExecutables.ResolveLaunchExecutable("./tool", second, env));
        Assert.Equal(script, AgentExecutables.ResolveLaunchExecutable(script, second, env));
        Assert.Null(AgentExecutables.ResolveLaunchExecutable("missing", second, env));

        // Relative PATH entries are relative to the child's working directory, as the shell treats them.
        var relative = new Dictionary<string, string> { ["PATH"] = Path.GetFileName(second) };
        Assert.Equal(other, AgentExecutables.ResolveLaunchExecutable("tool", dir.Path, relative));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(other, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Null(AgentExecutables.ResolveLaunchExecutable("tool", second, new Dictionary<string, string> { ["PATH"] = second }));
        }
    }

    [Fact]
    public void Malformed_null_detect_or_executables_fails_closed()
    {
        var nullDetect = new AgentDefinition { Id = "broken", Name = "Broken", Detect = null! };
        Assert.False(AgentExecutables.IsRecognized(nullDetect, "broken"));

        var nullExecutables = new AgentDefinition
        {
            Id = "broken",
            Name = "Broken",
            Detect = new AgentDetect { Executables = null! },
        };
        Assert.False(AgentExecutables.IsRecognized(nullExecutables, "broken"));
    }
}
