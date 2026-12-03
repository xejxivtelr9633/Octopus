using Avalonia.Controls;

namespace Octopus.App.Bots;

public partial class BotCategoryDialogView : UserControl
{
    public BotCategoryDialogView()
    {
        InitializeComponent();
    }

    public BotCategoryDialogView(BotCategoryDialogViewModel model) : this()
    {
        DataContext = model;
    }
}
