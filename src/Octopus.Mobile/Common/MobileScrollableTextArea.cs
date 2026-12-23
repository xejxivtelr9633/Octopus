using System.Globalization;
using AwAUI.UI;
using NativeTextArea = AwAUI.UI.TextArea;

namespace Octopus.Mobile.Common;

/// <summary>
/// Touch-scrollable multiline text editor for mobile pages.
/// AwAUI's <see cref="InputElement"/> is laid out as a paragraph box rather than a scroll container, so a bare
/// <c>&lt;textarea&gt;</c> cannot be scrolled by touch drag or wheel and clips soft-wrapped lines under default
/// <c>field-sizing: fixed</c>. Wrapping an auto-growing (<c>field-sizing: content</c>) textarea inside an
/// <c>overflow-y: auto</c> container gives smooth touch/wheel scrolling with native momentum and scroll chaining.
/// </summary>
public sealed class MobileScrollableTextArea : Component
{
    private const int LineHeightPx = 26;
    private const int VerticalPaddingPx = 28;
    private const int BorderHeightPx = 2;

    public string? Label { get; set; }
    public string? Value { get; set; }
    public string? Placeholder { get; set; }
    public Action<string>? ValueChanged { get; set; }
    public int Rows { get; set; } = 4;
    public int? MaxRows { get; set; }
    public int? MaxLength { get; set; }
    public string? ErrorText { get; set; }
    public bool Disabled { get; set; }
    public bool ReadOnly { get; set; }
    public string? Class { get; set; }
    public string? TestId { get; set; }

    protected override Node Build()
    {
        var rows = Math.Max(1, Rows);
        var maxRows = MaxRows is { } mr ? Math.Max(rows, mr) : Math.Max(rows, 8);
        var minHeight = Math.Max(44, (rows * LineHeightPx) + VerticalPaddingPx);
        var maxHeight = Math.Max(minHeight, (maxRows * LineHeightPx) + VerticalPaddingPx);
        var innerMinHeight = Math.Max(42, minHeight - BorderHeightPx);
        var hasError = !string.IsNullOrEmpty(ErrorText);
        var limit = MaxLength;
        var currentValue = Value ?? string.Empty;

        var input = new NativeTextArea
        {
            Value = currentValue,
            Placeholder = Placeholder,
            Disabled = Disabled,
            ReadOnly = ReadOnly,
            Role = Role.TextBox,
            Class = "mob-textarea-input",
            Style = $"min-height: {innerMinHeight.ToString(CultureInfo.InvariantCulture)}px;",
            OnInput = e =>
            {
                var next = e.Value;
                if (limit is >= 0 && next.Length > limit.Value)
                {
                    next = next[..limit.Value];
                }

                ValueChanged?.Invoke(next);
            },
        };
        input.Attributes["data-slot"] = "mob-textarea-input";
        input.Attributes["rows"] = rows.ToString(CultureInfo.InvariantCulture);
        if (limit is >= 0)
        {
            input.Attributes["maxlength"] = limit.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (hasError)
        {
            input.Attributes["aria-invalid"] = "true";
        }

        var scrollBox = new Div
        {
            Class = "mob-textarea-scroll",
            Style = $"min-height: {minHeight.ToString(CultureInfo.InvariantCulture)}px; max-height: {maxHeight.ToString(CultureInfo.InvariantCulture)}px;",
            Children = [input],
        };
        scrollBox.Attributes["data-slot"] = "mob-textarea-scroll";
        if (hasError)
        {
            scrollBox.Attributes["data-invalid"] = "true";
        }

        if (Disabled)
        {
            scrollBox.Attributes["data-disabled"] = "true";
        }

        var children = new List<Node>(3);
        if (!string.IsNullOrEmpty(Label))
        {
            var labelNode = new Text(Label) { Class = "mob-textarea-label" };
            labelNode.Attributes["data-slot"] = "mob-textarea-label";
            children.Add(labelNode);
        }

        children.Add(scrollBox);

        if (hasError)
        {
            var errorNode = new Text(ErrorText!) { Class = "mob-textarea-error" };
            errorNode.Attributes["data-slot"] = "mob-textarea-error";
            errorNode.Attributes["role"] = "alert";
            children.Add(errorNode);
        }

        var rootClass = string.IsNullOrWhiteSpace(Class)
            ? "mob-textarea-field"
            : $"mob-textarea-field {Class}";
        var root = new Div
        {
            Class = rootClass,
            Children = [.. children],
        };
        root.Attributes["data-slot"] = "mob-textarea";
        if (!string.IsNullOrWhiteSpace(TestId))
        {
            root.Attributes["data-testid"] = TestId;
        }

        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is MobileScrollableTextArea next
        && string.Equals(Label, next.Label, StringComparison.Ordinal)
        && string.Equals(Value, next.Value, StringComparison.Ordinal)
        && string.Equals(Placeholder, next.Placeholder, StringComparison.Ordinal)
        && Equals(ValueChanged, next.ValueChanged)
        && Rows == next.Rows
        && MaxRows == next.MaxRows
        && MaxLength == next.MaxLength
        && string.Equals(ErrorText, next.ErrorText, StringComparison.Ordinal)
        && Disabled == next.Disabled
        && ReadOnly == next.ReadOnly
        && string.Equals(Class, next.Class, StringComparison.Ordinal)
        && string.Equals(TestId, next.TestId, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var next = (MobileScrollableTextArea)other;
        Label = next.Label;
        Value = next.Value;
        Placeholder = next.Placeholder;
        ValueChanged = next.ValueChanged;
        Rows = next.Rows;
        MaxRows = next.MaxRows;
        MaxLength = next.MaxLength;
        ErrorText = next.ErrorText;
        Disabled = next.Disabled;
        ReadOnly = next.ReadOnly;
        Class = next.Class;
        TestId = next.TestId;
    }
}
