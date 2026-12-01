namespace Octopus.App.Bots.Groups;

/// <summary>Requests opening the Bot Group right panel on a specific tab or inline member process inspector.</summary>
public sealed record OpenBotGroupRightPanelRequested(
    BotGroupRightTab? Tab = null,
    string? InspectBotId = null,
    string? InspectChatId = null);

/// <summary>Requests inserting an <c>@BotName</c> mention into the active Bot Group composer.</summary>
public sealed record InsertBotGroupMentionRequested(string BotId, IBotGroupService? GroupService = null);
