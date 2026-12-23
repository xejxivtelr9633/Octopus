using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Platform;

/// <summary>
/// Mobile confirmation page for incoming <c>octopus://provider/import</c> (OPIP v1) deep links.
/// Targets the signed-in user's Octopus Cloud host (auto-waking hibernated cloud machines on confirm)
/// or any paired remote desktop host via <see cref="IRemoteWorkspace.UpdateHostSettingsAsync"/>.
/// </summary>
public sealed class ProviderImportPage : Component
{
    private ProviderImportPayload? _payload;
    private readonly HashSet<string> _selectedKeys = new(StringComparer.Ordinal);
    private string? _selectedHostId;
    private bool _revealApiKey;
    private bool _pinToLauncher = true;
    private bool _isImporting;
    private bool _completed;
    private string? _parseError;
    private string? _statusText;
    private string? _errorText;

    public string ImportUri { get; set; } = "";
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public ProviderImportPayload? ParsedPayload => _payload;
    public string? SelectedHostId => _selectedHostId;
    public string? StatusText => _statusText;
    public string? ErrorText => _errorText;
    public bool Completed => _completed;

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        ParseInitialUri();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _)
    {
        if (IsMounted) Invalidate();
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        if (IsMounted) Invalidate();
    }

    private void ParseInitialUri()
    {
        _selectedKeys.Clear();
        _parseError = null;
        _errorText = null;
        _statusText = null;
        _completed = false;

        if (!ProviderImportLink.TryParseString(ImportUri, out var payload, out var err) || payload is null)
        {
            _payload = null;
            _parseError = err ?? Bi("无法解析提供商导入链接。", "Invalid provider import link.");
            return;
        }

        _payload = payload;
        foreach (var item in payload.Items.Where(static i => i.SelectedByDefault))
        {
            _selectedKeys.Add(KeyOf(item));
        }

        if (_selectedKeys.Count == 0 && payload.Items.Count > 0)
        {
            _selectedKeys.Add(KeyOf(payload.Items[0]));
        }

        SelectDefaultTargetHost();
    }

    private void SelectDefaultTargetHost()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var candidates = GetCandidateHosts(workspace);
        if (candidates.Count == 0)
        {
            _selectedHostId = null;
            return;
        }

        if (!string.IsNullOrWhiteSpace(_payload?.CloudMachineId))
        {
            var matched = candidates.FirstOrDefault(h =>
                string.Equals(h.CloudMachineId, _payload.CloudMachineId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                _selectedHostId = matched.Id;
                return;
            }
        }

        // Prefer Octopus Cloud first when target includes Cloud (or when no local desktop exists on mobile).
        var cloud = candidates.FirstOrDefault(static h => h.IsCloud);
        _selectedHostId = cloud?.Id ?? candidates[0].Id;
    }

    public async Task<bool> ConfirmImportAsync(CancellationToken cancellationToken = default)
    {
        if (_payload is null || _isImporting)
        {
            return false;
        }

        var selectedItems = _payload.Items.Where(i => _selectedKeys.Contains(KeyOf(i))).ToList();
        if (selectedItems.Count == 0)
        {
            _errorText = Bi("请至少选择一个协议端点。", "Select at least one protocol endpoint.");
            if (IsMounted) Invalidate();
            return false;
        }

        var workspace = Workspace ?? MobileHost.Workspace;
        var targetHost = ResolveSelectedHost(workspace);

        _isImporting = true;
        _errorText = null;
        _statusText = null;
        if (IsMounted) Invalidate();

        try
        {
            if (targetHost is null)
            {
                if (workspace.CloudMachine is not null)
                {
                    PostStatus(Bi("正在唤醒 Octopus Cloud 云主机…", "Waking Octopus Cloud machine…"));
                    targetHost = await workspace.WakeCloudAsync(host: null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    throw new InvalidOperationException(Bi(
                        "未找到可用的 Octopus Cloud 云主机或已配对电脑，请先登录账号并开通云主机。",
                        "No Octopus Cloud machine or paired host found. Sign in and provision a cloud host first."));
                }
            }
            else if (targetHost.IsCloud && !targetHost.IsOnline)
            {
                PostStatus(Bi("正在唤醒 Octopus Cloud 并建立加密连接…", "Waking Octopus Cloud and establishing encrypted tunnel…"));
                targetHost = await workspace.WakeCloudAsync(targetHost, cancellationToken).ConfigureAwait(false) ?? targetHost;
            }

            if (targetHost is null)
            {
                throw new InvalidOperationException(Bi("无法连接到目标 Octopus Cloud 云主机。", "Could not connect to the target Octopus Cloud machine."));
            }

            PostStatus(Bi($"正在加密推送配置到「{targetHost.Name}」…", $"Pushing providers securely to \"{targetHost.Name}\"…"));

            var upserts = BuildUpserts(selectedItems, _payload.Source, _pinToLauncher);
            _ = await workspace.UpdateHostSettingsAsync(
                targetHost,
                new UpdateHostSettingsMessage { UpsertProviders = upserts },
                cancellationToken).ConfigureAwait(false);

            MobileUiDispatcher.Post(() =>
            {
                _isImporting = false;
                _completed = true;
                _errorText = null;
                _statusText = Bi(
                    $"已成功配置 {upserts.Count} 个模型提供商到「{targetHost.Name}」。",
                    $"Configured {upserts.Count} model provider(s) on \"{targetHost.Name}\".");
                if (IsMounted) Invalidate();
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException or OperationCanceledException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _isImporting = false;
                _errorText = ex.Message;
                _statusText = null;
                if (IsMounted) Invalidate();
            });
            return false;
        }
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var candidates = GetCandidateHosts(workspace);
        var selectedHost = ResolveSelectedHost(workspace);
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_parseError))
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(_parseError) { Class = "mob-pill mob-pill-danger" }],
            });
        }
        else if (_payload is { } payload)
        {
            var hostSummary = payload.Items.Select(static i => i.TargetHost).FirstOrDefault(static h => !string.IsNullOrWhiteSpace(h))
                ?? payload.Items.Select(static i => i.BaseUrl).FirstOrDefault()
                ?? "unknown";
            var hasInsecureHttp = payload.Items.Any(static i => i.IsInsecureHttp);
            var rawKey = payload.Items.Select(static i => i.ApiKey).FirstOrDefault(static k => !string.IsNullOrWhiteSpace(k)) ?? "";

            // 1. Target host verification (anti-phishing)
            var headerInfo = new List<Node>
            {
                new ListCell
                {
                    Title = hostSummary,
                    Subtitle = Bi("目标 API 主机（请核实域名防钓鱼）", "Target API Host (Verify Domain)"),
                    Trailing = new Text(hasInsecureHttp ? "HTTP" : "HTTPS")
                    {
                        Class = hasInsecureHttp ? "mob-pill mob-pill-danger" : "mob-pill mob-pill-success",
                    },
                },
            };

            if (!string.IsNullOrWhiteSpace(payload.Source))
            {
                headerInfo.Add(new ListCell
                {
                    Title = Bi("来源", "Source"),
                    Subtitle = payload.Source,
                });
            }

            if (!string.IsNullOrEmpty(rawKey))
            {
                headerInfo.Add(new ListCell
                {
                    Title = Bi("API 密钥", "API Key"),
                    Subtitle = _revealApiKey ? rawKey : MaskSecret(rawKey),
                    Trailing = new MobileButton
                    {
                        Label = _revealApiKey ? Bi("隐藏", "Hide") : Bi("显示", "Show"),
                        Variant = MobileButtonVariant.Tinted,
                        OnClick = _ =>
                        {
                            _revealApiKey = !_revealApiKey;
                            if (IsMounted) Invalidate();
                        },
                    },
                });
            }

            children.Add(new ListGroup { Header = Bi("导入来源与凭据", "Source & Credentials"), Children = [.. headerInfo] });

            // 2. Destination host (Octopus Cloud / paired desktop hosts)
            var targetRows = new List<Node>();
            if (candidates.Count == 0 && workspace.CloudMachine is null)
            {
                targetRows.Add(new ListCell
                {
                    Title = Bi("未检测到 Octopus Cloud 云主机", "No Octopus Cloud machine found"),
                    Subtitle = Bi("请先登录 Octopus 账号并在「设备」页创建云主机。", "Sign in and provision an Octopus Cloud machine in Devices first."),
                });
            }
            else if (candidates.Count == 0 && workspace.CloudMachine is { } cloudMachine)
            {
                targetRows.Add(new ListCell
                {
                    Title = string.IsNullOrWhiteSpace(cloudMachine.Name) ? "Octopus Cloud" : cloudMachine.Name,
                    Subtitle = Bi($"状态：{cloudMachine.State}（确认后自动唤醒并下发）", $"State: {cloudMachine.State} (auto-wakes on confirm)"),
                });
            }
            else
            {
                foreach (var host in candidates)
                {
                    var captured = host;
                    var isSelected = selectedHost is not null && string.Equals(selectedHost.Id, captured.Id, StringComparison.Ordinal);
                    var statusHint = captured.IsCloud
                        ? (captured.IsOnline
                            ? Bi("Octopus Cloud · 在线", "Octopus Cloud · Online")
                            : Bi("Octopus Cloud · 确认时自动唤醒", "Octopus Cloud · Auto-wakes on confirm"))
                        : (captured.IsOnline
                            ? Bi("已配对电脑 · 在线", "Paired computer · Online")
                            : Bi("已配对电脑 · 离线", "Paired computer · Offline"));
                    targetRows.Add(new ListCell
                    {
                        Title = captured.Name,
                        Subtitle = statusHint,
                        Trailing = new MobileSwitch
                        {
                            Checked = isSelected,
                            CheckedChanged = v =>
                            {
                                if (v)
                                {
                                    _selectedHostId = captured.Id;
                                    if (IsMounted) Invalidate();
                                }
                            },
                        },
                    });
                }
            }

            children.Add(new ListGroup { Header = Bi("目标设备", "Target Host"), Children = [.. targetRows] });

            // 3. Protocol endpoints
            var endpointRows = new List<Node>();
            foreach (var item in payload.Items)
            {
                var captured = item;
                var key = KeyOf(captured);
                endpointRows.Add(new ListCell
                {
                    Title = $"{captured.Name} ({ProviderProtocolNames.DisplayLabel(captured.Protocol)})",
                    Subtitle = captured.BaseUrl,
                    Trailing = new MobileSwitch
                    {
                        Checked = _selectedKeys.Contains(key),
                        CheckedChanged = v =>
                        {
                            if (v) _selectedKeys.Add(key);
                            else _selectedKeys.Remove(key);
                            if (IsMounted) Invalidate();
                        },
                    },
                });
            }

            endpointRows.Add(new ListCell
            {
                Title = Bi("置顶到快捷启动菜单", "Pin to quick-launch menu"),
                Trailing = new MobileSwitch
                {
                    Checked = _pinToLauncher,
                    CheckedChanged = v =>
                    {
                        _pinToLauncher = v;
                        if (IsMounted) Invalidate();
                    },
                },
            });

            children.Add(new ListGroup { Header = Bi($"协议端点（{payload.Items.Count}）", $"Protocol Endpoints ({payload.Items.Count})"), Children = [.. endpointRows] });

            if (!string.IsNullOrWhiteSpace(_errorText))
            {
                children.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
            }

            if (!string.IsNullOrWhiteSpace(_statusText))
            {
                children.Add(new Div { Class = "mob-card", Children = [new Text(_statusText) { Class = "mob-pill mob-pill-success" }] });
            }

            var canConfirm = !_isImporting && _selectedKeys.Count > 0 && (selectedHost is not null || workspace.CloudMachine is not null);
            children.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new MobileButton
                    {
                        Label = _isImporting
                            ? Bi("正在配置…", "Configuring…")
                            : _completed
                                ? Bi("完成并返回", "Done")
                                : Bi("确认配置到目标设备", "Confirm Import"),
                        Variant = MobileButtonVariant.Filled,
                        Disabled = !canConfirm && !_completed,
                        IsLoading = _isImporting,
                        OnClick = ev =>
                        {
                            if (_completed)
                            {
                                Navigator?.Back();
                            }
                            else
                            {
                                _ = ConfirmImportAsync();
                            }
                        },
                    },
                ],
            });
        }

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "mobile-provider-import-page";

        return new Page
        {
            Title = Bi("导入模型提供商", "Import Model Provider"),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Bi("导入模型提供商", "Import Model Provider"),
                Subtitle = "OPIP v1",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [body],
        };
    }

    private void PostStatus(string text) =>
        MobileUiDispatcher.Post(() =>
        {
            _statusText = text;
            if (IsMounted) Invalidate();
        });

    private static List<RemoteHost> GetCandidateHosts(IRemoteWorkspace workspace) =>
        [
            .. workspace.Hosts
                .Where(static h => h.IsCloud || (h.IsPaired && h.IsOnline))
                .OrderByDescending(static h => h.IsCloud)
                .ThenByDescending(static h => h.IsOnline),
        ];

    private RemoteHost? ResolveSelectedHost(IRemoteWorkspace workspace)
    {
        var candidates = GetCandidateHosts(workspace);
        if (candidates.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_selectedHostId))
        {
            var match = candidates.FirstOrDefault(h => string.Equals(h.Id, _selectedHostId, StringComparison.Ordinal));
            if (match is not null) return match;
        }
        return candidates[0];
    }

    private static List<HostProviderUpsertMessage> BuildUpserts(
        List<ProviderImportItem> items,
        string? source,
        bool pinToLauncher)
    {
        var list = new List<HostProviderUpsertMessage>(items.Count);
        foreach (var item in items)
        {
            var pinAgents = pinToLauncher
                ? (item.PinAgents.Count > 0
                    ? [.. item.PinAgents.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim())]
                    : item.Protocol switch
                    {
                        ProviderProtocol.Anthropic => new List<string> { "claude" },
                        ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => new List<string> { "gemini" },
                        _ => new List<string> { "codex" },
                    })
                : null;

            list.Add(new HostProviderUpsertMessage
            {
                ExternalId = string.IsNullOrWhiteSpace(item.ExternalId) ? null : item.ExternalId.Trim(),
                Source = string.IsNullOrWhiteSpace(source) ? "deep-link" : source.Trim(),
                Name = string.IsNullOrWhiteSpace(item.Name)
                    ? (item.TargetHost ?? item.Protocol.ToString())
                    : item.Name.Trim(),
                Protocol = ProviderProtocolNames.ToConfigName(item.Protocol),
                BaseUrl = item.Protocol == ProviderProtocol.GeminiOfficialKey ? "" : item.BaseUrl.Trim().TrimEnd('/'),
                Enabled = true,
                AllowRemoteTunnel = item.AllowRemoteTunnel,
                ApiKey = string.IsNullOrWhiteSpace(item.ApiKey) ? null : item.ApiKey.Trim(),
                AuthEnvPreference = item.Protocol == ProviderProtocol.Anthropic
                    ? (item.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                    : null,
                IsolateConfigDir = item.IsolateConfigDir,
                EnableAutoModeServer = item.Protocol == ProviderProtocol.Anthropic && item.EnableAutoModeServer,
                ReplaceModels = item.Models.Count > 0,
                ModelIds = [.. item.Models.Where(static m => m.Enabled).Select(static m => m.Id)],
                Models = item.Models.Count > 0
                    ?
                    [
                        .. item.Models.Select(static m => new HostProviderModelMessage
                        {
                            Id = m.Id,
                            DisplayName = m.DisplayName,
                            Enabled = m.Enabled,
                            Tier = m.Tier == ModelSlotTier.None ? null : m.Tier.ToString(),
                            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                            ContextWindow = m.ContextWindow,
                        }),
                    ]
                    : null,
                PinAgents = pinAgents,
            });
        }

        return list;
    }

    private static string MaskSecret(string secret)
    {
        var trimmed = secret.Trim();
        if (trimmed.Length <= 8) return new string('•', trimmed.Length);
        return $"{trimmed[..4]}••••••••{trimmed[^4..]}";
    }

    private static string KeyOf(ProviderImportItem item) =>
        $"{item.Protocol}:{item.BaseUrl}:{item.Name}";

    private static string Bi(string zh, string en) =>
        MobileLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? zh : en;
}
