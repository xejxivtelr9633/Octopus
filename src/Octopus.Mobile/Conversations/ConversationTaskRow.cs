using AwA.Arc;
using AwAUI.UI;

namespace Octopus.Mobile.Conversations;

/// <summary>One line of a plan or task list, with its state in front.</summary>
internal static class ConversationTaskRow
{
    public static Div Build(string title, string status, string? detail)
    {
        var (icon, state) = status switch
        {
            "completed" => (ArcIcons.Check, "mob-task-done"),
            "in_progress" => (ArcIcons.CircleDot, "mob-task-active"),
            "failed" => (ArcIcons.X, "mob-step-failed"),
            _ => (ArcIcons.Circle, "mob-task-pending"),
        };
        var text = new NodeList { new Text(title) };
        if (!string.IsNullOrEmpty(detail)) text.Add(new Text(detail) { Class = "mob-card-muted" });
        return new Div
        {
            Class = $"mob-task-row {state}",
            Children = [new Svg(icon) { Class = "mob-inline-icon" }, new Div { Class = "mob-col", Children = text }],
        };
    }
}
