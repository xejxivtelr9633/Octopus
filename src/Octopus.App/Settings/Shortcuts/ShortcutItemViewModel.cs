using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Shell.Keymap;

namespace Octopus.App.Settings.Shortcuts;

/// <summary>An interactive shortcut row on the Shortcuts settings page.</summary>
public sealed partial class ShortcutItemViewModel : ObservableObject
{
    private readonly ShortcutDescriptor _descriptor;
    private readonly ShortcutsViewModel _owner;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private IReadOnlyList<IReadOnlyList<string>> _combos = [];
    [ObservableProperty] private bool _isModified;
    [ObservableProperty] private bool _isCapturing;
    [ObservableProperty] private string? _validationHint;
    [ObservableProperty] private bool _hasConflict;
    [ObservableProperty] private string _conflictMessage = "";

    public ShortcutItemViewModel(ShortcutDescriptor descriptor, ShortcutsViewModel owner)
    {
        _descriptor = descriptor;
        _owner = owner;
    }

    public AppCommand? Command => _descriptor.Command;
    public bool IsEditable => _descriptor.IsEditable;
    public bool IsBuiltIn => !_descriptor.IsEditable;

    public bool HasCombos => Combos.Count > 0;
    public bool IsCleared => IsEditable && !HasCombos;
    public bool ShowBadges => !IsCapturing && HasCombos;
    public bool ShowUnassigned => !IsCapturing && !HasCombos;
    public bool HasValidationHint => !string.IsNullOrWhiteSpace(ValidationHint);
    public bool CanClear => IsEditable && HasCombos && !IsCapturing;
    public bool CanReset => IsEditable && IsModified && !IsCapturing;

    public string EditTooltip => ShortcutText.Edit;
    public string ClearLabel => ShortcutText.Clear;
    public string ResetLabel => ShortcutText.Reset;
    public string PressShortcutText => ShortcutText.PressShortcut;
    public string NotSetLabel => ShortcutText.NotSet;
    public string ModifiedLabel => ShortcutText.Modified;
    public string BuiltInLabel => ShortcutText.BuiltIn;
    public string ReplaceLabel => ShortcutText.Replace;
    public string CancelLabel => ShortcutText.Cancel;

    public void RefreshFrom(IAppKeymap keymap)
    {
        Title = _descriptor.GetTitle();
        Combos = _descriptor.GetCombos(keymap);
        IsModified = Command is { } cmd && keymap.IsOverridden(cmd);
        NotifyDerivedProperties();
    }

    internal void SetConflict(string message)
    {
        ConflictMessage = message;
        HasConflict = true;
    }

    internal void ClearConflict()
    {
        HasConflict = false;
        ConflictMessage = "";
    }

    partial void OnCombosChanged(IReadOnlyList<IReadOnlyList<string>> value) => NotifyDerivedProperties();
    partial void OnIsModifiedChanged(bool value) => NotifyDerivedProperties();
    partial void OnIsCapturingChanged(bool value) => NotifyDerivedProperties();
    partial void OnValidationHintChanged(string? value) => OnPropertyChanged(nameof(HasValidationHint));

    private void NotifyDerivedProperties()
    {
        OnPropertyChanged(nameof(HasCombos));
        OnPropertyChanged(nameof(IsCleared));
        OnPropertyChanged(nameof(ShowBadges));
        OnPropertyChanged(nameof(ShowUnassigned));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(CanReset));
        OnPropertyChanged(nameof(EditTooltip));
        OnPropertyChanged(nameof(ClearLabel));
        OnPropertyChanged(nameof(ResetLabel));
        OnPropertyChanged(nameof(PressShortcutText));
        OnPropertyChanged(nameof(NotSetLabel));
        OnPropertyChanged(nameof(ModifiedLabel));
        OnPropertyChanged(nameof(BuiltInLabel));
        OnPropertyChanged(nameof(ReplaceLabel));
        OnPropertyChanged(nameof(CancelLabel));
    }

    [RelayCommand]
    private void BeginCapture()
    {
        if (IsEditable)
        {
            _owner.BeginCapture(this);
        }
    }

    [RelayCommand]
    private void Clear() => _owner.ClearShortcut(this);

    [RelayCommand]
    private void Reset() => _owner.ResetShortcut(this);

    [RelayCommand]
    private void ResolveConflictReplace() => _owner.ResolveConflictReplace(this);

    [RelayCommand]
    private void ResolveConflictCancel() => _owner.ResolveConflictCancel(this);
}
