using Avalonia.Threading;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    private static Task<T> OnLocalUiAsync<T>(Func<Task<T>> action) =>
        Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.InvokeAsync(action);
}
