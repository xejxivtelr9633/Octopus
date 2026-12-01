using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Octopus.App.Settings.Shortcuts;

public partial class ShortcutsPageView : UserControl
{
    private ShortcutsViewModel? _subscribedModel;

    public ShortcutsPageView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribedModel is not null)
        {
            _subscribedModel.CaptureStarted -= OnCaptureStarted;
            _subscribedModel.CancelCapture();
        }
        _subscribedModel = DataContext as ShortcutsViewModel;
        _subscribedModel?.CaptureStarted += OnCaptureStarted;
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        if (_subscribedModel is not null)
        {
            _subscribedModel.CaptureStarted -= OnCaptureStarted;
            _subscribedModel.CancelCapture();
            _subscribedModel = null;
        }
    }

    private void OnCaptureStarted(object? sender, EventArgs e) => Focus();

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShortcutsViewModel vm || !vm.IsCapturing)
        {
            return;
        }
        vm.HandleCapturedKey(e.Key, e.KeyModifiers);
        e.Handled = true;
    }
}
