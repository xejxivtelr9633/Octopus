using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Shell.QuickJump;

public enum QuickJumpHitKind
{
    Session,
    File,
    Project,
    Group,
    Bot,
    Host,
    Command,
}

/// <summary>One selectable row inside the desktop Quick Jump / Command Palette overlay.</summary>
public sealed partial class QuickJumpHitViewModel : ObservableObject
{
    private readonly Action _execute;

    public QuickJumpHitViewModel(
        QuickJumpHitKind kind,
        string category,
        string title,
        string subtitle,
        string badge,
        LucideIconKind iconKind,
        string? colorHex,
        Action execute,
        bool isAttention = false,
        bool isWorking = false)
    {
        Kind = kind;
        Category = category;
        Title = title;
        Subtitle = subtitle;
        Badge = badge;
        IconKind = iconKind;
        HasColorDot = !string.IsNullOrWhiteSpace(colorHex) && Color.TryParse(colorHex, out _);
        DotBrush = HasColorDot ? new SolidColorBrush(Color.Parse(colorHex!)) : Brushes.Transparent;
        _execute = execute;
        IsAttention = isAttention;
        IsWorking = isWorking;
    }

    public QuickJumpHitKind Kind { get; }
    public string Category { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Badge { get; }
    public LucideIconKind IconKind { get; }
    public bool HasColorDot { get; }
    public IBrush DotBrush { get; }
    public bool IsAttention { get; }
    public bool IsWorking { get; }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public string AccessibleName => string.Join(", ", new[] { Category, Title, Subtitle, Badge }.Where(s => !string.IsNullOrWhiteSpace(s)));

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Execute() => _execute();
}
