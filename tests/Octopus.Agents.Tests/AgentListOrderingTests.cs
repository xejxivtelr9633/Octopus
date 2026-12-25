namespace Octopus.Agents.Tests;

public class AgentListOrderingTests
{
    private static List<(string Id, bool On)> Rows(params (string, bool)[] rows) => [.. rows];

    private static List<string> Arrange(List<(string Id, bool On)> rows, params string[] saved) =>
        [.. AgentListOrdering.Arrange(rows, r => r.Id, r => r.On, saved).Select(r => r.Id)];

    [Fact]
    public void Disabled_agents_go_to_the_end_in_catalog_order()
    {
        var rows = Rows(("a", false), ("b", true), ("c", true), ("d", false));
        Assert.Equal(["b", "c", "a", "d"], Arrange(rows));
    }

    [Fact]
    public void Saved_order_wins_and_unknown_agents_follow_in_catalog_order()
    {
        var rows = Rows(("a", true), ("b", true), ("c", true), ("d", true));
        Assert.Equal(["c", "a", "b", "d"], Arrange(rows, "c", "a"));
    }

    [Fact]
    public void Saved_order_is_case_insensitive_and_ignores_stale_ids()
    {
        var rows = Rows(("a", true), ("b", true));
        Assert.Equal(["b", "a"], Arrange(rows, "gone", "B", "A"));
    }

    [Fact]
    public void A_disabled_agent_keeps_its_saved_place_when_enabled_again()
    {
        var saved = new[] { "c", "a", "b" };
        Assert.Equal(["c", "b", "a"], Arrange(Rows(("a", false), ("b", true), ("c", true)), saved));
        Assert.Equal(["c", "a", "b"], Arrange(Rows(("a", true), ("b", true), ("c", true)), saved));
    }

    [Theory]
    [InlineData("a", "c", false, new[] { "b", "a", "c", "d" })]
    [InlineData("a", "c", true, new[] { "b", "c", "a", "d" })]
    [InlineData("d", "a", false, new[] { "d", "a", "b", "c" })]
    [InlineData("b", "b", true, new[] { "a", "b", "c", "d" })]
    [InlineData("x", "b", true, new[] { "a", "b", "c", "d" })]
    [InlineData("a", "x", true, new[] { "a", "b", "c", "d" })]
    public void Move_puts_the_source_beside_the_target(string source, string target, bool after, string[] expected)
    {
        Assert.Equal(expected, AgentListOrdering.Move(["a", "b", "c", "d"], source, target, after));
    }
}
