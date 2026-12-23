using AwA.Arc;
using AwAUI.Controls.Primitives;
using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// Presence-aware popup surface that applies AwA.Arc's standard floating menu animation
/// (<c>arc-menu-in</c> 580ms spring entrance and <c>arc-menu-out</c> 130ms exit via <see cref="PresenceGate"/>)
/// to anchored popovers and menus whose open state is managed outside an Arc <see cref="AwA.Arc.Popover"/> or
/// <see cref="DropdownMenu"/>. Caches the last rendered content while the exit animation runs, and snaps
/// immediately under <see cref="ArcMotionLevel.Off"/> or headless test runs without an explicit clock.
/// </summary>
public sealed class AwArcPopupSurface : Component
{
    private const string ArcMotionClasses =
        "octopus-arc-popup data-[state=open]:animate-arc-menu-in " +
        "data-[state=closed]:animate-arc-menu-out data-[state=closed]:pointer-events-none";

    private const string StaticClasses = "octopus-arc-popup";

    private NodeList? _cachedChildren;
    private string? _cachedClass;
    private string? _cachedStyle;
    private string _cachedSide = "bottom";
    private string? _cachedOrigin;
    private string? _cachedSlot;
    private bool _cachedStopPointerDown;
    private bool _cachedStopClick;
    private Ref<Element>? _cachedElementRef;
    private int? _cachedTabIndex;
    private Action<KeyEvent>? _cachedOnKeyDown;
    private AttributeDictionary? _cachedAttributes;
    private bool _hasMountedOnce;

    /// <summary>Whether the popup surface is currently open.</summary>
    public bool Present { get; set; }

    /// <summary>Additional CSS classes applied to the popup surface element.</summary>
    public string? Class { get; set; }

    /// <summary>Inline styles (positioning, dimensions, z-index) applied to the popup surface element.</summary>
    public string? Style { get; set; }

    /// <summary>Popper side (<c>bottom</c>, <c>top</c>, <c>left</c>, <c>right</c>) driving Arc's 5px directional travel.</summary>
    public string Side { get; set; } = "bottom";

    /// <summary>Optional CSS <c>transform-origin</c> (defaults to the edge facing the anchor based on <see cref="Side"/>).</summary>
    public string? Origin { get; set; }

    /// <summary>Optional <c>data-slot</c> attribute on the popup surface element.</summary>
    public string? Slot { get; set; }

    /// <summary>When <c>true</c>, stops pointer-down propagation on the surface element.</summary>
    public bool StopPointerDown { get; set; }

    /// <summary>When <c>true</c>, stops click propagation on the surface element.</summary>
    public bool StopClick { get; set; }

    /// <summary>Optional element ref forwarded to the popup surface element.</summary>
    public Ref<Element>? ElementRef { get; set; }

    /// <summary>Optional tabindex forwarded to the popup surface element.</summary>
    public int? TabIndex { get; set; }

    /// <summary>Optional keydown handler forwarded to the popup surface element.</summary>
    public Action<KeyEvent>? OnKeyDown { get; set; }

    /// <summary>Direct child nodes rendered inside the popup surface.</summary>
    public NodeList? Children { get; set; }

    /// <summary>Optional lazy factory invoked only when <see cref="Present"/> is <c>true</c>.</summary>
    public Func<Node?>? ContentFactory { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    [CaptureUnmatchedAttributes]
    public AttributeDictionary? Attributes { get; set; }

    protected override Node Build()
    {
        var motionLevel = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        var animate = motionLevel != ArcMotionLevel.Off;

        if (Present)
        {
            _hasMountedOnce = true;
            _cachedChildren = ResolveOpenChildren();
            _cachedClass = Class;
            _cachedStyle = Style;
            _cachedSide = NormalizeSide(Side);
            _cachedOrigin = Origin;
            _cachedSlot = Slot;
            _cachedStopPointerDown = StopPointerDown;
            _cachedStopClick = StopClick;
            _cachedElementRef = ElementRef;
            _cachedTabIndex = TabIndex;
            _cachedOnKeyDown = OnKeyDown;
            _cachedAttributes = Attributes is { Count: > 0 } ? new AttributeDictionary(Attributes) : null;
        }
        else if (!animate || !_hasMountedOnce)
        {
            ClearCache();
            return new Fragment();
        }

        var surface = BuildSurface(animate);
        if (!animate)
        {
            return surface;
        }

        return new PresenceGate
        {
            Present = Present,
            Children = [surface],
        };
    }

    protected override void OnUnmount()
    {
        ClearCache();
        _hasMountedOnce = false;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwArcPopupSurface o
        && !Present
        && !o.Present;

    protected override void AdoptProps(Component other)
    {
        var o = (AwArcPopupSurface)other;
        Present = o.Present;
        Class = o.Class;
        Style = o.Style;
        Side = o.Side;
        Origin = o.Origin;
        Slot = o.Slot;
        StopPointerDown = o.StopPointerDown;
        StopClick = o.StopClick;
        ElementRef = o.ElementRef;
        TabIndex = o.TabIndex;
        OnKeyDown = o.OnKeyDown;
        Children = o.Children;
        ContentFactory = o.ContentFactory;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        Attributes = o.Attributes;
    }

    private NodeList ResolveOpenChildren()
    {
        if (ContentFactory is not null)
        {
            var built = ContentFactory();
            return built is not null ? new NodeList { built } : new NodeList();
        }

        return Children ?? new NodeList();
    }

    private Div BuildSurface(bool animate)
    {
        var baseClass = animate ? ArcMotionClasses : StaticClasses;
        var combinedClass = string.IsNullOrWhiteSpace(_cachedClass)
            ? baseClass
            : string.Concat(baseClass, " ", _cachedClass);

        var origin = string.IsNullOrWhiteSpace(_cachedOrigin)
            ? DefaultOriginForSide(_cachedSide)
            : _cachedOrigin;
        var combinedStyle = AppendTransformOrigin(_cachedStyle, origin);

        var div = new Div
        {
            Ref = _cachedElementRef,
            Class = combinedClass,
            Style = combinedStyle,
            TabIndex = Present ? _cachedTabIndex : null,
            OnKeyDown = Present ? _cachedOnKeyDown : null,
            OnPointerDown = _cachedStopPointerDown ? static e => e.StopPropagation() : null,
            OnClick = _cachedStopClick ? static e => e.StopPropagation() : null,
            Children = _cachedChildren ?? new NodeList(),
        };

        if (_cachedAttributes is { Count: > 0 })
        {
            var attrs = new List<KeyValuePair<string, object?>>(_cachedAttributes.Count);
            foreach (var kv in _cachedAttributes)
            {
                attrs.Add(kv);
            }

            div.MergeAttributes(attrs);
        }

        if (!string.IsNullOrWhiteSpace(_cachedSlot))
        {
            div.Attributes["data-slot"] = _cachedSlot;
        }

        div.Attributes["data-state"] = Present ? "open" : "closed";
        div.Attributes["data-side"] = _cachedSide;
        if (!Present)
        {
            div.Attributes["aria-hidden"] = "true";
        }

        return div;
    }

    private void ClearCache()
    {
        _cachedChildren = null;
        _cachedClass = null;
        _cachedStyle = null;
        _cachedOrigin = null;
        _cachedSlot = null;
        _cachedElementRef = null;
        _cachedOnKeyDown = null;
        _cachedAttributes = null;
    }

    private static string NormalizeSide(string? side) => side?.ToLowerInvariant() switch
    {
        "top" => "top",
        "left" => "left",
        "right" => "right",
        _ => "bottom",
    };

    private static string DefaultOriginForSide(string side) => side switch
    {
        "top" => "bottom center",
        "left" => "right center",
        "right" => "left center",
        _ => "top center",
    };

    private static string AppendTransformOrigin(string? style, string origin)
    {
        var originDecl = $"transform-origin: {origin};";
        if (string.IsNullOrWhiteSpace(style))
        {
            return originDecl;
        }

        var trimmed = style.Trim();
        return trimmed.EndsWith(';')
            ? $"{trimmed} {originDecl}"
            : $"{trimmed}; {originDecl}";
    }
}
