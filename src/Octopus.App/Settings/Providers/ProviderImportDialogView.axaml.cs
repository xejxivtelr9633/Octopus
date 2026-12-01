using Avalonia.Controls;

namespace Octopus.App.Settings.Providers;

public partial class ProviderImportDialogView : UserControl
{
    public ProviderImportDialogView()
    {
        InitializeComponent();
    }

    public ProviderImportDialogView(ProviderImportDialogViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }
}
