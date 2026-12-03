using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Octopus.Mobile.Shell;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Bots;

public sealed partial class BotDetailPage : TKCode.Arc.Mobile.Page, IClosablePage
{
    public BotDetailPage(BotDetailViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        DefaultAgentSheet.PropertyChanged += (_, e) =>
        {
            if (e.Property == Sheet.IsOpenProperty && !DefaultAgentSheet.IsOpen)
                DefaultModelMenu.IsOpen = false;
        };
    }

    private void OpenDefaultModelMenu(object? sender, RoutedEventArgs e)
    {
        DefaultModelMenu.PlacementTarget = DefaultModelButton;
        DefaultModelMenu.Width = DefaultModelButton.Bounds.Width;
        DefaultModelMenu.DataContext = DataContext;
        DefaultModelMenu.IsOpen = true;
        if (DefaultModelOptions.SelectedIndex >= 0)
            DefaultModelOptions.ScrollIntoView(DefaultModelOptions.SelectedIndex);
    }

    private void OnDefaultModelTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control source) return;
        var item = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (item is null) return;
        DefaultModelOptions.SelectedIndex = DefaultModelOptions.IndexFromContainer(item);
        DefaultModelMenu.IsOpen = false;
    }

    private void OnDefaultModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            DefaultModelMenu.IsOpen = false;
            DefaultModelButton.Focus();
            e.Handled = true;
        }
    }

    public void OnClosed() => (DataContext as IDisposable)?.Dispose();
}
