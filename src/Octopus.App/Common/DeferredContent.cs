using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Metadata;

namespace Octopus.App.Common;

/// <summary>
/// A part of the window that most sessions never show (the setup guide, the plugin marketplace, the bot panels, the
/// popover menus): it is built from <see cref="ContentTemplate"/> the first time <see cref="IsRealized"/> turns true, or
/// when code calls <see cref="Realize"/>, and then kept. A hidden control still costs its styles, resources and bindings,
/// so the shell leaves these out of the start-up tree; showing and hiding them stays with the surrounding bindings.
/// The template's root sees the host's data context, like a control written in place.
/// </summary>
public sealed class DeferredContent : Control
{
    public static readonly StyledProperty<bool> IsRealizedProperty =
        AvaloniaProperty.Register<DeferredContent, bool>(nameof(IsRealized));

    public static readonly StyledProperty<IDataTemplate?> ContentTemplateProperty =
        AvaloniaProperty.Register<DeferredContent, IDataTemplate?>(nameof(ContentTemplate));

    /// <summary>Raised once, right after the content has been built and added.</summary>
    public event EventHandler? Realized;

    /// <summary>True builds the content (once); false afterwards leaves it in place.</summary>
    public bool IsRealized
    {
        get => GetValue(IsRealizedProperty);
        set => SetValue(IsRealizedProperty, value);
    }

    [Content]
    public IDataTemplate? ContentTemplate
    {
        get => GetValue(ContentTemplateProperty);
        set => SetValue(ContentTemplateProperty, value);
    }

    /// <summary>The built content; null until it is first needed.</summary>
    public Control? Content { get; private set; }

    /// <summary>Builds the content now if it is not built yet, and returns it.</summary>
    public Control? Realize()
    {
        if (Content is not null || ContentTemplate is not { } template)
        {
            return Content;
        }
        var content = template.Build(DataContext);
        if (content is null)
        {
            return null;
        }
        Content = content;
        LogicalChildren.Add(content);
        VisualChildren.Add(content);
        InvalidateMeasure();
        Realized?.Invoke(this, EventArgs.Empty);
        return content;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // The XAML loader may set the binding before the template, so either one arriving last builds the content.
        if ((change.Property == IsRealizedProperty || change.Property == ContentTemplateProperty) && IsRealized)
        {
            Realize();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Content is null)
        {
            return default;
        }
        Content.Measure(availableSize);
        return Content.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Content?.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
