using System.Text;
using System.Text.Json;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    /// <summary>
    /// Renders an Agent GUI conversation using the format and privacy switches configured in the header export popover.
    /// </summary>
    public string RenderAgentConversationExport(AwAgentGuiTabState state, SessionExportOptions? optionsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var options = optionsOverride ?? BuildExportOptions(state);
        var project = _projects.Current;
        var metadata = new SessionExportMetadata(
            Title: string.IsNullOrWhiteSpace(state.AgentName) ? "Conversation" : state.AgentName,
            Project: project?.Name,
            WorkingDirectory: state.WorkingDirectory,
            AgentId: state.AgentId,
            AgentName: state.AgentName,
            Model: string.IsNullOrWhiteSpace(state.Composer.SelectedModelId) ? null : state.Composer.SelectedModelId);

        var doc = AwSessionTranscriptExporter.FromTimeline(
            metadata,
            state.Messages,
            includeFullToolOutput: options.ToolOutputMode == SessionExportToolOutputMode.Full,
            includeDiffs: options.IncludeDiffs);
        return AwSessionTranscriptExporter.Export(doc, options);
    }

    /// <summary>Exports a live Agent GUI conversation to Markdown, JSON, or self-contained HTML.</summary>
    public async Task<string?> ExportAgentConversationAsync(
        AwAgentGuiTabState state,
        string? targetPath = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(state);
        var options = BuildExportOptions(state);
        var content = RenderAgentConversationExport(state, options);
        var (ext, filterName) = ExportFormatFileInfo(options.Format);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var savedPath = targetPath;
        if (string.IsNullOrWhiteSpace(savedPath) && _platformServices.StoragePicker.IsSupported)
        {
            try
            {
                var saveFile = await _platformServices.StoragePicker.SaveFileAsync(
                    new AwAUI.Platform.FilePickerOptions
                    {
                        Title = isZh ? $"导出对话为 {filterName}" : $"Export conversation as {filterName}",
                        FileTypes = { new AwAUI.Platform.FilePickerFileType(filterName) { Patterns = { $"*.{ext}" } } },
                    },
                    cancellationToken).ConfigureAwait(false);
                savedPath = saveFile?.Path;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                savedPath = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            try
            {
                var dir = Path.GetDirectoryName(savedPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(savedPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
                var savedNotice = isZh
                    ? $"已导出到 {Path.GetFileName(savedPath)}"
                    : $"Exported to {Path.GetFileName(savedPath)}";
                RunOnUi(() =>
                {
                    state.StatusText = savedNotice;
                    _ = ClearTemporaryStatusTextAsync(state, savedNotice);
                });
                return savedPath;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        _ = _platformServices.Clipboard.SetTextAsync(content);
        var notice = isZh
            ? $"已导出为 {filterName} 并复制到剪贴板"
            : $"Exported as {filterName} and copied to clipboard";
        RunOnUi(() =>
        {
            state.StatusText = notice;
            _ = ClearTemporaryStatusTextAsync(state, notice);
        });
        return null;
    }

    /// <summary>Exports a saved Explorer session's transcript to Markdown, JSON, or self-contained HTML.</summary>
    public async Task<string?> ExportExplorerSessionAsync(
        AwSessionItemRow row,
        SessionExportFormat format,
        string? targetPath = null,
        SessionExportOptions? optionsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
        if (sessionService is null || row.SourceInfo is not { } info)
        {
            return null;
        }

        try
        {
            var transcript = await sessionService.ReadAsync(info, cancellationToken).ConfigureAwait(false);
            if (_disposed)
            {
                return null;
            }

            var project = _projects.Current;
            var workingDir = !string.IsNullOrWhiteSpace(row.WorkspacePath) ? row.WorkspacePath : project?.Path;
            var projectName = project?.Name
                ?? (!string.IsNullOrWhiteSpace(workingDir) ? Path.GetFileName(workingDir.TrimEnd('/', '\\')) : null);
            var agentName = _agentCatalog.Find(info.AgentId)?.Name ?? info.AgentId;
            var doc = AwSessionTranscriptExporter.FromTranscript(transcript, projectName, workingDir, agentName);
            var options = optionsOverride ?? new SessionExportOptions(
                Format: format,
                RedactSecrets: true,
                MaskHomeDirectory: true,
                ToolOutputMode: SessionExportToolOutputMode.Summary,
                IncludeDiffs: true);
            var content = AwSessionTranscriptExporter.Export(doc, options);
            var (ext, filterName) = ExportFormatFileInfo(options.Format);
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

            var savedPath = targetPath;
            if (string.IsNullOrWhiteSpace(savedPath) && _platformServices.StoragePicker.IsSupported)
            {
                var saveFile = await _platformServices.StoragePicker.SaveFileAsync(
                    new AwAUI.Platform.FilePickerOptions
                    {
                        Title = isZh ? $"导出会话为 {filterName}" : $"Export session as {filterName}",
                        FileTypes = { new AwAUI.Platform.FilePickerFileType(filterName) { Patterns = { $"*.{ext}" } } },
                    },
                    cancellationToken).ConfigureAwait(false);
                savedPath = saveFile?.Path;
                if (string.IsNullOrWhiteSpace(savedPath))
                {
                    return null;
                }
            }

            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                var dir = Path.GetDirectoryName(savedPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllTextAsync(savedPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
                NoticeRaised?.Invoke(this, isZh ? $"已导出到 {Path.GetFileName(savedPath)}" : $"Exported to {Path.GetFileName(savedPath)}");
                return savedPath;
            }

            _ = _platformServices.Clipboard.SetTextAsync(content);
            NoticeRaised?.Invoke(this, isZh ? $"已导出为 {filterName} 并复制到剪贴板" : $"Exported as {filterName} and copied to clipboard");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            await Dialogs.ConfirmAsync(
                AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "导出会话失败" : "Export session failed",
                e.Message,
                AppLangResources.Get(AppLangResourceKind.MigrateFailedClose),
                ct: cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private static SessionExportOptions BuildExportOptions(AwAgentGuiTabState state)
    {
        var format = state.ExportFormat?.ToLowerInvariant() switch
        {
            "json" => SessionExportFormat.Json,
            "html" => SessionExportFormat.Html,
            _ => SessionExportFormat.Markdown,
        };
        return new SessionExportOptions(
            Format: format,
            RedactSecrets: state.ExportRedactSecrets,
            MaskHomeDirectory: true,
            ToolOutputMode: state.ExportIncludeFullToolOutput
                ? SessionExportToolOutputMode.Full
                : SessionExportToolOutputMode.Summary,
            IncludeDiffs: state.ExportIncludeDiffs);
    }

    private static (string Extension, string FilterName) ExportFormatFileInfo(SessionExportFormat format) => format switch
    {
        SessionExportFormat.Json => ("json", "JSON"),
        SessionExportFormat.Html => ("html", "HTML"),
        _ => ("md", "Markdown"),
    };
}
