using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.FileSystem;

namespace Octopus.App.Dialogs;

/// <summary>
/// Form for relocating a local project to a new directory on disk, with an inline built-in folder browser.
/// </summary>
public partial class RelocateProjectView : UserControl
{
    private readonly IPickerService? _pickers;
    private readonly Func<IFolderBrowser?>? _browserFactory;

    public RelocateProjectView() : this("", null)
    {
    }

    public RelocateProjectView(
        string currentPath,
        IPickerService? pickers,
        string? initialPath = null,
        Func<IFolderBrowser?>? browserFactory = null)
    {
        _pickers = pickers;
        _browserFactory = browserFactory;
        InitializeComponent();

        CurrentPathText.Text = currentPath;
        TKCode.Arc.Tooltip.SetTip(CurrentPathText, currentPath);
        PathInput.Text = initialPath ?? currentPath;
        PathInput.PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(PathInput.Text))
            {
                PathInput.ErrorMessage = null;
            }
        };
        BrowseButton.Click += OnBrowseClick;
        BrowserView.SelectionChanged += () => BrowseSelectionChanged?.Invoke();
        BrowserView.FolderConfirmed += ApplyPickedFolder;
        BrowserView.CancelRequested += CancelBrowse;
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
    }

    public event Action? BrowseModeChanged;
    public event Action? BrowseSelectionChanged;

    public bool IsBrowsing => BrowserView.IsVisible;
    public bool CanConfirmBrowse => IsBrowsing && BrowserView.CanConfirm;
    public string FolderPath => (PathInput.Text ?? "").Trim();
    public string BrowseDialogTitle => AppLangResources.Get(AppLangResourceKind.FolderBrowserTitle);

    public void ShowError(string? message) => PathInput.ErrorMessage = message;

    public Task OpenBrowseAsync()
    {
        var browser = _browserFactory?.Invoke() ?? new LocalFolderBrowser(AppLangResources.Get(AppLangResourceKind.NewProjectLocalMachine));
        FormPanel.IsVisible = false;
        BrowserView.IsVisible = true;
        BrowseModeChanged?.Invoke();
        var startPath = FindNearestExistingDirectory(FolderPath);
        return BrowserView.OpenAsync(browser, startPath);
    }

    public void ConfirmBrowse()
    {
        if (!IsBrowsing || BrowserView.SelectedPath is not { Length: > 0 } picked) return;
        ApplyPickedFolder(picked);
    }

    public void CancelBrowse()
    {
        if (!IsBrowsing) return;
        BrowserView.CancelPending();
        BrowserView.IsVisible = false;
        FormPanel.IsVisible = true;
        BrowseModeChanged?.Invoke();
        PathInput.Focus();
    }

    public bool HandleEscape() => IsBrowsing && BrowserView.HandleEscape();

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (!IsBrowsing) PathInput.Focus();
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        BrowserView.CancelPending();
        base.OnUnloaded(e);
    }

    private void ApplyPickedFolder(string picked)
    {
        BrowserView.CancelPending();
        BrowserView.IsVisible = false;
        FormPanel.IsVisible = true;
        PathInput.Text = picked;
        PathInput.ErrorMessage = null;
        BrowseModeChanged?.Invoke();
        PathInput.Focus();
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        if (_browserFactory is not null)
        {
            await OpenBrowseAsync();
            return;
        }
        if (_pickers is not null)
        {
            var picked = await _pickers.PickFolderAsync();
            if (picked is not null)
            {
                PathInput.Text = picked;
                PathInput.ErrorMessage = null;
            }
            return;
        }
        await OpenBrowseAsync();
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsBrowsing)
        {
            e.Handled = BrowserView.HandleEscape();
        }
    }

    /// <summary>Walks up from a missing path to the closest existing ancestor so the folder browser opens nearby.</summary>
    internal static string? FindNearestExistingDirectory(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        try
        {
            var expanded = WorkspacePaths.ExpandHome(rawPath);
            if (!Path.IsPathFullyQualified(expanded)) return null;
            var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current)) return current;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                {
                    break;
                }
                current = parent;
            }
        }
        catch
        {
        }
        return null;
    }
}
