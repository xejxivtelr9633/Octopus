using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class HostPromptDispatchTests
{
    [Fact]
    public async Task One_argument_prompt_implementation_receives_sender_aware_interface_calls()
    {
        var workspace = new FakeHostWorkspace();
        var project = workspace.AddProject("Review", "/home/review");
        var item = workspace.AddItem(project, "Shared GUI", "claude", surface: ItemSurfaces.Gui);
        var message = new AcpPromptMessage { ItemId = item.Id, Text = "review prompt" };

        IHostWorkspace host = workspace;
        await host.PromptAsync(message);
        await host.PromptAsync(message, new PromptSenderContext("peer-key", "Review B"));

        Assert.True(workspace.ConversationOf(item.Id).Prompts.TryDequeue(out _));
        Assert.True(workspace.ConversationOf(item.Id).Prompts.TryDequeue(out _));
    }
}
