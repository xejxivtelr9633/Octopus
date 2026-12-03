using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

public sealed partial class RemoteBotConversationViewModel
{
    private CancellationTokenSource? _mentionQuery;
    private IReadOnlyList<MentionSpan> _mentionSpans = [];

    public ObservableCollection<FileMentionSuggestion> DeviceMentions { get; } = [];
    [ObservableProperty] public partial bool IsDeviceMentionPickerOpen { get; private set; }
    private bool SupportsDeviceMentions => IsConnected && _client is { } client
        && RemoteHello.Shared(client.OwnHello, client.HostHello).Contains(RemoteMethods.CapabilityAcpMentions);

    private void RefreshDeviceMentionTokens()
    {
        _mentionSpans = MentionText.Scan(InputText, MentionTokens);
        MentionTokens = MentionText.DistinctInOrder(_mentionSpans);
    }

    partial void OnComposerCaretIndexChanged(int value) => QueryDeviceMentions();

    [RelayCommand]
    private void ToggleDeviceMentions()
    {
        if (!SupportsDeviceMentions) return;
        if (IsDeviceMentionPickerOpen)
        {
            DismissDeviceMentions();
            return;
        }
        if (MentionText.FindQuery(InputText, ComposerCaretIndex, _mentionSpans) is null)
        {
            var caret = Math.Clamp(ComposerCaretIndex, 0, InputText.Length);
            var prefix = caret > 0 && !char.IsWhiteSpace(InputText[caret - 1]) ? " @" : "@";
            InputText = InputText.Insert(caret, prefix);
            ComposerCaretIndex = caret + prefix.Length;
        }
        QueryDeviceMentions();
        FocusComposerRequested?.Invoke();
    }

    public void DismissDeviceMentions()
    {
        _mentionQuery?.Cancel();
        _mentionQuery = null;
        DeviceMentions.Clear();
        IsDeviceMentionPickerOpen = false;
    }

    private void QueryDeviceMentions()
    {
        DismissDeviceMentions();
        if (!SupportsDeviceMentions || _client is not { } client || _itemId is not { } itemId ||
            MentionText.FindQuery(InputText, ComposerCaretIndex, _mentionSpans) is not { } query)
        {
            return;
        }
        var pending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _mentionQuery = pending;
        _ = FetchDeviceMentionsAsync(client, itemId, query.Query, pending);
    }

    private async Task FetchDeviceMentionsAsync(RemoteHostClient client, string itemId, string query, CancellationTokenSource pending)
    {
        try
        {
            await Task.Delay(100, pending.Token);
            var response = await client.ListMentionTargetsAsync(itemId, query, pending.Token);
            if (pending.IsCancellationRequested || _client != client || _itemId != itemId) return;
            var targets = response.Targets.Where(t => t.Kind == CollabMentionKinds.DeviceAgent).ToList();
            var duplicateNames = targets.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                var detail = duplicateNames.Contains(target.Name) ? target.TargetId : target.Subtitle;
                DeviceMentions.Add(new FileMentionSuggestion(target.Kind, target.TargetId, target.Name, target.AgentId, detail));
            }
            if (DeviceMentions.Count == 0) return;
            DeviceMentions[0].IsSelected = true;
            IsDeviceMentionPickerOpen = true;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            // Typing and reconnecting must keep the draft usable when a host cannot answer the picker.
        }
        finally
        {
            if (_mentionQuery == pending) _mentionQuery = null;
            pending.Dispose();
        }
    }

    public void MoveDeviceMentionSelection(int delta)
    {
        if (DeviceMentions.Count == 0) return;
        var selected = DeviceMentions.FirstOrDefault(m => m.IsSelected);
        var index = selected is null ? -1 : DeviceMentions.IndexOf(selected);
        var next = (index + delta + DeviceMentions.Count) % DeviceMentions.Count;
        for (var i = 0; i < DeviceMentions.Count; i++) DeviceMentions[i].IsSelected = i == next;
    }

    [RelayCommand]
    public void InsertDeviceMention(FileMentionSuggestion? suggestion)
    {
        if (suggestion is null || !DeviceMentions.Contains(suggestion) ||
            MentionText.FindQuery(InputText, ComposerCaretIndex, _mentionSpans) is not { } query)
        {
            return;
        }
        var label = MentionText.BuildLabel(suggestion.RelativePath, null, suggestion.Kind, suggestion.TargetId, MentionTokens);
        var token = new MentionToken(suggestion.Kind, suggestion.TargetId, label, suggestion.AgentId);
        var text = MentionText.InsertToken(InputText, query.Start, query.End, label);
        MentionTokens = [.. MentionTokens, token];
        InputText = text.Text;
        ComposerCaretIndex = text.Caret;
        DismissDeviceMentions();
        FocusComposerRequested?.Invoke();
    }
}
