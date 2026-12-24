using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;

namespace Octopus.App.Bots;

/// <summary>
/// Cloud desktop tools: a Bot reached through an IM channel has no Remote Desktop pane open, so the visible browser
/// would never be started for it. These tools start it on demand and hand login, 2FA and CAPTCHA steps to the owner.
/// </summary>
public sealed partial class BotScheduleMcpServer
{
    private const int DefaultDesktopKeepAliveMinutes = 30;
    private const int DefaultTakeoverKeepAliveMinutes = 120;
    private const int MaxDesktopKeepAliveMinutes = 480;
    private static readonly TimeSpan BrowserStartTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Resolves the cloud desktop controller; null (or unsupported) on machines without the desktop stack.</summary>
    public Func<ICloudDesktopHostService?>? CloudDesktopProvider { get; set; }

    private async Task<JsonObject> DesktopEnsureAsync(JsonObject? args, CancellationToken ct)
    {
        var minutes = KeepAliveMinutes(args, DefaultDesktopKeepAliveMinutes);
        var (status, endpoint, error) = await StartDesktopAsync(Str(args, "url"), minutes, ct).ConfigureAwait(false);
        if (error is not null) return Error(error);
        return Text(DescribeDesktop(status!, endpoint, minutes).ToJsonString());
    }

    private async Task<JsonObject> DesktopRequestTakeoverAsync(BotDefinition bot, string chatId, JsonObject? args, CancellationToken ct)
    {
        var reason = Str(args, "reason")?.Trim();
        if (string.IsNullOrWhiteSpace(reason)) return Error("reason is required: say what the owner has to do in the browser (for example \"log in to GitHub\").");

        var minutes = KeepAliveMinutes(args, DefaultTakeoverKeepAliveMinutes);
        var (status, endpoint, error) = await StartDesktopAsync(Str(args, "url"), minutes, ct).ConfigureAwait(false);
        if (error is not null) return Error(error);

        // The work item makes the request visible on the Bot's Home panel even when the owner is not looking at the chat.
        var title = Str(args, "title")?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = "Browser needs you: " + Shorten(reason, 80);
        var item = _bots.AddWorkItem(
            bot.Id,
            title,
            BotWorkItemStatus.NeedsYou,
            question: reason,
            options: ["Done, continue", "Cancel"],
            chatId: chatId);

        var payload = DescribeDesktop(status!, endpoint, minutes);
        if (item is not null) payload["work_item_id"] = item.Id;
        payload["next_steps"] =
            "Now tell the owner, in their language and in the channel they are using, exactly what to do and where: open the " +
            "Octopus Cloud machine and switch to its Remote Desktop pane (desktop right panel, or the full-screen desktop on the phone app), " +
            "finish the step in the visible Chromium window, then reply here once done. " +
            "Do not type secrets on their behalf and do not poll; end your turn and continue when they answer. " +
            "When they confirm, mark the work item done with work_item_set_status and carry on over CDP.";
        return Text(payload.ToJsonString());
    }

    private async Task<(DesktopStatusMessage? Status, string? Endpoint, string? Error)> StartDesktopAsync(string? url, int keepAliveMinutes, CancellationToken ct)
    {
        var desktop = CloudDesktopProvider?.Invoke();
        if (desktop is null || !desktop.IsSupported)
        {
            return (null, null, "The cloud desktop is only available on Octopus Cloud machines; this host has no desktop or browser stack.");
        }

        var status = await desktop.EnsureAsync(
            new DesktopEnsureMessage { LaunchChrome = true, InitialUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim() },
            ct).ConfigureAwait(false);
        if (!status.Supported || !string.IsNullOrEmpty(status.Reason))
        {
            return (null, null, $"The cloud desktop is not available ({status.Reason ?? "unsupported"}).");
        }

        desktop.KeepAlive(TimeSpan.FromMinutes(keepAliveMinutes));
        var endpoint = await desktop.WaitForBrowserAsync(BrowserStartTimeout, ct).ConfigureAwait(false);
        return (status, endpoint, null);
    }

    private static JsonObject DescribeDesktop(DesktopStatusMessage status, string? endpoint, int keepAliveMinutes)
    {
        var payload = new JsonObject
        {
            ["desktop_running"] = status.Running,
            ["display"] = ":1",
            ["browser_ready"] = endpoint is not null,
            ["keep_alive_minutes"] = keepAliveMinutes,
        };
        if (endpoint is not null)
        {
            payload["cdp_endpoint"] = endpoint;
            payload["connect_hint"] = "chromium.connectOverCDP(\"" + endpoint + "\") with Playwright; reuse the existing context and its logged-in profile.";
        }
        else
        {
            payload["warning"] = "The browser did not accept CDP connections yet. Retry desktop_ensure in a few seconds.";
        }
        return payload;
    }

    private static int KeepAliveMinutes(JsonObject? args, int defaultMinutes) =>
        Math.Clamp(Int(args, "keep_alive_minutes") ?? defaultMinutes, 1, MaxDesktopKeepAliveMinutes);

    private static IEnumerable<JsonObject> BuildCloudDesktopToolSchemas()
    {
        yield return Tool(
            "desktop_ensure",
            "Octopus Cloud only. Start the built-in desktop and its visible Chromium browser if they are not running (they are NOT running " +
            "by default when nobody has the Remote Desktop pane open), keep them alive, and return the Chrome DevTools Protocol endpoint to drive " +
            "with Playwright/CDP. Cookies and logins persist across runs. Call this before any browser work, then follow the octopus-desktop skill.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["url"] = new JsonObject { ["type"] = "string", ["description"] = "Optional http(s) URL to open in a tab." },
                    ["keep_alive_minutes"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = string.Create(CultureInfo.InvariantCulture,
                            $"Keep the desktop from being reclaimed as idle for this long (default {DefaultDesktopKeepAliveMinutes}, max {MaxDesktopKeepAliveMinutes})."),
                    },
                },
            });
        yield return Tool(
            "desktop_request_takeover",
            "Octopus Cloud only. Ask the owner to do a human-only step in the browser (login, QR scan, 2FA, CAPTCHA, confirmation). Starts the " +
            "browser (optionally at `url`), keeps it alive for the owner, and adds a needsYou work item. Afterwards message the owner with " +
            "channel_send_message (or reply in the chat) telling them to open the Remote Desktop pane of this Cloud machine, then end your turn " +
            "and resume when they reply.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "What the owner has to do, e.g. \"Log in to GitHub and complete 2FA\"." },
                    ["url"] = new JsonObject { ["type"] = "string", ["description"] = "Optional http(s) URL to open for the owner (usually the login page)." },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Optional work item title." },
                    ["keep_alive_minutes"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = string.Create(CultureInfo.InvariantCulture,
                            $"How long to keep the browser alive while waiting (default {DefaultTakeoverKeepAliveMinutes}, max {MaxDesktopKeepAliveMinutes})."),
                    },
                },
                ["required"] = new JsonArray("reason"),
            });
    }
}
