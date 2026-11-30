using System.Windows.Input;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel : IAgentConversationContext
{
    bool IAgentComposerContext.IsInputEnabled => true;
    ICommand IAgentComposerContext.ToggleCommandPopupCommand => new CommunityToolkit.Mvvm.Input.RelayCommand(() => IsCommandPopupOpen = !IsCommandPopupOpen);
    ICommand IAgentComposerContext.ToggleFilePopupCommand => new CommunityToolkit.Mvvm.Input.RelayCommand(() => IsFilePopupOpen = !IsFilePopupOpen);
    ICommand IAgentComposerContext.ToggleRouteModeCommand => ToggleRouteModeCommand;
    ICommand IAgentComposerContext.PickImageCommand => PickImageCommand;
    ICommand IAgentComposerContext.ComposerActionCommand => ComposerActionCommand;
    ICommand IAgentConversationContext.UseQuickPromptCommand => UseQuickPromptCommand;
}
