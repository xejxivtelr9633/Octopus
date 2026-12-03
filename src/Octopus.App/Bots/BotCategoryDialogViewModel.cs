using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Agents;
using Octopus.App.Bots.Groups;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

public sealed record BotCategoryDialogResult(string Name, IReadOnlyList<string> BotIds);

/// <summary>ViewModel for the "New bot group label" dialog: a category name plus the bots to move into it.</summary>
public sealed partial class BotCategoryDialogViewModel : ObservableObject
{
    public BotCategoryDialogViewModel(
        IReadOnlyList<BotDefinition> availableBots,
        IAgentCatalog? catalog = null,
        IProjectIconStore? icons = null)
    {
        // Bots without a group are the natural candidates for a new category; preselect them.
        foreach (var bot in availableBots)
        {
            var agentName = catalog?.Find(bot.AgentId)?.Name ?? bot.AgentId;
            Members.Add(new BotGroupMemberOptionViewModel(
                bot,
                agentName,
                isSelected: string.IsNullOrWhiteSpace(bot.Group),
                icons?.Load(bot.Image),
                OnMemberSelectionChanged));
        }

        SyncMemberDerivedState();
    }

    public ObservableCollection<BotGroupMemberOptionViewModel> Members { get; } = [];

    public event EventHandler? ValidationChanged;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial int SelectedCount { get; private set; }
    [ObservableProperty] public partial string MembersHeading { get; private set; } = "";
    [ObservableProperty] public partial bool CanConfirm { get; private set; }
    [ObservableProperty] public partial bool HasValidationError { get; private set; }

    partial void OnNameChanged(string value)
    {
        SyncMemberDerivedState();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    public BotCategoryDialogResult? BuildResult()
    {
        var selectedIds = Members.Where(m => m.IsSelected).Select(m => m.BotId).ToList();
        if (selectedIds.Count == 0 || string.IsNullOrWhiteSpace(Name))
        {
            return null;
        }
        return new BotCategoryDialogResult(Name.Trim(), selectedIds);
    }

    private void OnMemberSelectionChanged()
    {
        SyncMemberDerivedState();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SyncMemberDerivedState()
    {
        SelectedCount = Members.Count(m => m.IsSelected);
        MembersHeading = AppLangResources.Format(AppLangResourceKind.BotGroupDialogMembersLabel, SelectedCount);
        var nameMissing = string.IsNullOrWhiteSpace(Name);
        CanConfirm = SelectedCount > 0 && !nameMissing;
        HasValidationError = SelectedCount == 0 || nameMissing;
    }
}
