using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Providers;

/// <summary>
/// Handles <c>octopus://provider/import</c> (OPIP v1) deep links and manual pasted import links/JSON:
/// validates the link, opens the explicit confirmation modal with host verification, and persists credentials
/// strictly through <see cref="IModelProviderService"/> (<c>ISecretStore</c>) only after user confirmation
/// (design/25-提供商深链导入协议.md).
/// </summary>
public sealed class ProviderDeepLinkImporter(
    IModelProviderService providers,
    IAgentCatalog catalog,
    IAgentScanner scanner,
    IWindowAccessor windows,
    ISettingsNavigator navigator,
    ProviderImportDraftBridge draftBridge)
{
    private readonly SemaphoreSlim _promptGate = new(1, 1);

    public Task HandleImportUriAsync(Uri uri) =>
        HandleCoreAsync(() =>
        {
            var ok = ProviderImportLink.TryParse(uri, out var payload, out var error);
            return (ok, payload, error);
        });

    public Task HandleImportStringAsync(string rawText) =>
        HandleCoreAsync(() =>
        {
            var ok = ProviderImportLink.TryParseString(rawText, out var payload, out var error);
            return (ok, payload, error);
        });

    /// <summary>Opens a paste dialog for <c>octopus://provider/import?...</c> links or OPIP v1 JSON.</summary>
    public async Task PromptPasteAndImportAsync()
    {
        var raw = await Dispatcher.UIThread.InvokeAsync(ShowPasteDialogAsync);
        if (string.IsNullOrWhiteSpace(raw)) return;
        await HandleImportStringAsync(raw);
    }

    private async Task HandleCoreAsync(Func<(bool Ok, ProviderImportPayload? Payload, string? Error)> parse)
    {
        var (ok, payload, error) = parse();
        if (!ok || payload is null)
        {
            await ShowErrorAsync(
                GetText("无法解析提供商导入链接", "Invalid provider import link"),
                error ?? GetText("该链接不符合 octopus://provider/import 协议格式。", "Not a valid octopus://provider/import link."));
            return;
        }

        if (!await _promptGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => ShowConfirmDialogAsync(payload));
        }
        finally
        {
            _promptGate.Release();
        }
    }

    private async Task<string?> ShowPasteDialogAsync()
    {
        if (windows.Window is not { } owner) return null;

        var input = new TKCode.Arc.Input
        {
            Placeholder = "octopus://provider/import?v=1&baseUrl=... 或 OPIP v1 JSON",
            Size = ControlSize.Small,
            IsLabelVisible = false,
        };
        var hint = new TextBlock
        {
            Text = GetText(
                "粘贴来自 New API、中转站控制台或团队成员分享的 octopus://provider/import 链接，或直接粘贴 OPIP v1 JSON。",
                "Paste an octopus://provider/import link from New API, a relay dashboard, or a teammate, or paste raw OPIP v1 JSON."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.78,
        };

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { hint, input },
        };

        var cancelBtn = new TKCode.Arc.Button
        {
            Content = GetText("取消", "Cancel"),
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
        };
        var continueBtn = new TKCode.Arc.Button
        {
            Content = GetText("解析并预览", "Parse & Preview"),
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelBtn, continueBtn },
        };

        var dialog = new Dialog
        {
            Size = ControlSize.Medium,
            Title = GetText("从链接导入提供商", "Import Provider from Link"),
            Description = "",
            Content = body,
            Actions = actions,
        };
        dialog.Resources[DialogSurfaceTokens.Key(DialogSurfaceTokenKind.PanelWidthMD)] = 520.0;

        cancelBtn.Click += (_, _) => dialog.Close(null);
        continueBtn.Click += (_, _) => dialog.Close(input.Text?.Trim());

        var result = await dialog.ShowAsync(owner);
        return result as string;
    }

    private async Task ShowConfirmDialogAsync(ProviderImportPayload payload)
    {
        if (windows.Window is not { } owner) return;

        var model = new ProviderImportDialogViewModel(payload, providers, catalog, scanner);
        var view = new ProviderImportDialogView(model);

        var testBtn = new TKCode.Arc.Button
        {
            Content = model.TestButtonLabel,
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
        };
        var advancedBtn = new TKCode.Arc.Button
        {
            Content = model.AdvancedEditButtonLabel,
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
        };
        var cancelBtn = new TKCode.Arc.Button
        {
            Content = model.CancelButtonLabel,
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
        };
        var openSettingsBtn = new TKCode.Arc.Button
        {
            Content = model.OpenProvidersSettingsLabel,
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            IsVisible = false,
        };
        var importBtn = new TKCode.Arc.Button
        {
            Content = model.ImportButtonLabel,
            Variant = ButtonVariant.Primary,
            Size = ControlSize.Small,
            IsEnabled = model.CanImport,
        };

        void SyncButtons()
        {
            testBtn.IsEnabled = model.CanTest;
            testBtn.IsVisible = !model.IsCompleted;
            advancedBtn.IsEnabled = model.CanOpenInSettings;
            advancedBtn.IsVisible = !model.IsCompleted;
            importBtn.Content = model.ImportButtonLabel;
            importBtn.IsEnabled = model.CanImport;
            importBtn.IsVisible = !model.IsCompleted;
            importBtn.IsLoading = model.IsBusy;
            cancelBtn.Content = model.CancelButtonLabel;
            cancelBtn.IsEnabled = !model.IsBusy;
            openSettingsBtn.IsVisible = model.IsCompleted;
        }

        model.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(SyncButtons);

        var leftGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { testBtn, advancedBtn },
        };
        var rightGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelBtn, openSettingsBtn, importBtn },
        };
        var actionsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children = { leftGroup, rightGroup },
        };
        Grid.SetColumn(leftGroup, 0);
        Grid.SetColumn(rightGroup, 2);

        var dialog = new Dialog
        {
            Size = ControlSize.Medium,
            Title = model.TitleText,
            Description = "",
            Content = view,
            Actions = actionsGrid,
        };
        dialog.Resources[DialogSurfaceTokens.Key(DialogSurfaceTokenKind.PanelWidthMD)] = 580.0;

        testBtn.Click += async (_, _) => await model.TestConnectionAsync();
        importBtn.Click += async (_, _) => await model.ImportAsync();
        cancelBtn.Click += (_, _) => dialog.Close(false);
        openSettingsBtn.Click += (_, _) =>
        {
            dialog.Close(true);
            navigator.OpenSettings("providers");
        };
        advancedBtn.Click += (_, _) =>
        {
            var draft = model.BuildFirstSelectedEditorDraft();
            dialog.Close(false);
            if (draft is not null)
            {
                draftBridge.Publish(draft);
                navigator.OpenSettings("providers");
            }
        };

        await dialog.ShowAsync(owner);
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (windows.Window is not { } owner) return;
            await Dialog.ConfirmAsync(owner, title, message, GetText("关闭", "Close"), "", isDanger: false);
        });
    }

    private static string GetText(string zh, string en) =>
        ArcLanguage.Culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase) ? zh : en;
}
