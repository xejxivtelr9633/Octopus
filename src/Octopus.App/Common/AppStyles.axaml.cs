using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using TKCode.Arc;

namespace Octopus.App.Common;

/// <summary>The app's shared styles (AppStyles.axaml).</summary>
public partial class AppStyles : Styles
{
    static AppStyles()
    {
        MenuSurface.IsOpenProperty.Changed.AddClassHandler<MenuSurface>(OnMenuSurfaceIsOpenChanged);
    }

    public AppStyles()
    {
        AvaloniaXamlLoader.Load(this);

        // Arc's context-menu variant renders a fallback "..." ellipsis glyph on rows without an Icon.
        // Keep the icon column aligned when sibling rows have icons, but never draw the placeholder dots.
        Add(new Style(s => s
            .OfType<MenuEntry>()
            .Class(":context")
            .Not(n => n.Class(":checked"))
            .PropertyEquals(MenuEntry.ToggleTypeProperty, MenuEntryToggleType.None)
            .PropertyEquals(MenuEntry.IconProperty, null)
            .Template()
            .OfType<ArcGlyph>()
            .Name("PART_Icon"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        });

        // Collapse the empty leading icon gutter when every entry in a menu surface has no icon or toggle.
        Add(new Style(s => s
            .OfType<MenuSurface>()
            .Class("no-icons")
            .Descendant()
            .OfType<MenuEntry>()
            .Template()
            .OfType<Panel>()
            .Name("PART_IconSlot"))
        {
            Setters =
            {
                new Setter(Layoutable.WidthProperty, 0.0),
                new Setter(Layoutable.MarginProperty, new Thickness(0)),
            },
        });
    }

    private static void OnMenuSurfaceIsOpenChanged(MenuSurface surface, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            return;
        }
        var sawEntry = false;
        var hasAnyIcon = false;
        foreach (var item in surface.Items)
        {
            if (item is MenuEntry entry)
            {
                sawEntry = true;
                if (entry.Icon is not null || entry.ToggleType != MenuEntryToggleType.None || entry.IsChecked)
                {
                    hasAnyIcon = true;
                    break;
                }
            }
            else if (item is not MenuEntrySeparator && item is not MenuEntryLabel)
            {
                hasAnyIcon = true;
                break;
            }
        }
        surface.Classes.Set("no-icons", sawEntry && !hasAnyIcon);
    }
}
