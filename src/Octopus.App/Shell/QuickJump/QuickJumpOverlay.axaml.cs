using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Octopus.App.Shell.QuickJump;

namespace Octopus.App.Shell;

public partial class QuickJumpOverlay : UserControl
{
    private QuickJumpViewModel? _model;

    public QuickJumpOverlay()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnOverlayKeyDown, RoutingStrategies.Tunnel);
    }

    public event EventHandler? CloseRequested;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.PropertyChanged -= OnModelPropertyChanged;
        _model = DataContext as QuickJumpViewModel;
        if (_model is not null)
        {
            _model.PropertyChanged += OnModelPropertyChanged;
            if (_model.IsOpen)
            {
                FocusInputAtEnd();
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            FocusInputAtEnd();
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model is null) return;
        if (e.PropertyName == nameof(QuickJumpViewModel.IsOpen))
        {
            if (_model.IsOpen)
            {
                FocusInputAtEnd();
            }
            else
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (e.PropertyName == nameof(QuickJumpViewModel.SelectedIndex))
        {
            BringSelectedIntoView(_model.SelectedIndex);
        }
    }

    private void FocusInputAtEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_model is { IsOpen: true })
            {
                QueryBox.Focus();
                var len = QueryBox.Text?.Length ?? 0;
                QueryBox.SelectionStart = len;
                QueryBox.SelectionEnd = len;
            }
        }, DispatcherPriority.Input);
    }

    private void BringSelectedIntoView(int index)
    {
        if (index < 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            var container = ResultsList.ContainerFromIndex(index);
            if (container is Control control)
            {
                control.BringIntoView();
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is not { IsOpen: true }) return;
        switch (e.Key)
        {
            case Key.Down:
                _model.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                _model.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                _model.ExecuteSelected();
                e.Handled = true;
                break;
            case Key.Escape:
                _model.Close();
                e.Handled = true;
                break;
        }
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is not null)
        {
            _model.Close();
            e.Handled = true;
        }
    }

    private void OnCardPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;
}
