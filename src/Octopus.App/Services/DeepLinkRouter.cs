using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Plugins.Marketplace;

namespace Octopus.App.Services;

/// <summary>
/// Central dispatcher for incoming <c>octopus://</c> desktop protocol URIs (<c>auth-done</c>, <c>bot/import</c>,
/// <c>plugin/install</c>, <c>provider/import</c>).
/// </summary>
public static class DeepLinkRouter
{
    public static void Dispatch(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (BotShareCodec.IsBotImportUri(uri))
        {
            _ = HandleBotImportUriAsync(uri);
        }
        else if (PluginInstallLink.IsPluginInstallUri(uri))
        {
            _ = AppHost.Get<PluginDeepLinkInstaller>().HandleInstallUriAsync(uri);
        }
        else if (ProviderImportLink.IsProviderImportUri(uri))
        {
            _ = AppHost.Get<ProviderDeepLinkImporter>().HandleImportUriAsync(uri);
        }
    }

    private static async Task HandleBotImportUriAsync(Uri uri)
    {
        if (!BotShareCodec.TryDecode(uri, out var payload, out _) || payload is null)
        {
            return;
        }
        var dialogs = AppHost.Get<IDialogService>();
        if (!await dialogs.ConfirmBotImportAsync(payload))
        {
            return;
        }
        AppHost.Get<IBotService>().ImportBot(payload);
    }
}
