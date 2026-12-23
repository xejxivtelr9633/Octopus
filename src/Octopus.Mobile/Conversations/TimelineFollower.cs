using AwAUI.UI;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// Keeps a timeline at its end while content grows, until the reader scrolls up; coming back to the end resumes it.
/// </summary>
internal sealed class TimelineFollower(Func<ScrollController?> findScroll, Action followingChanged)
{
    /// <summary>How near the end counts as back at it: about one line of text plus the padding below.</summary>
    internal const double ResumeDistance = 36;

    private UIRoot? _root;
    private ScrollController? _scroll;
    private double _lastOffset;
    private bool _moving;

    public bool IsFollowing { get; private set; } = true;

    public void Attach(UIRoot root)
    {
        _root = root;
        root.LayoutCompleted += OnLayoutCompleted;
    }

    public void Detach()
    {
        _root?.LayoutCompleted -= OnLayoutCompleted;
        _root = null;
        Bind(null);
    }

    public void FollowNow()
    {
        SetFollowing(true);
        MoveToEnd();
    }

    /// <summary>The reader asked for something above the end.</summary>
    public void StopFollowing() => SetFollowing(false);

    /// <summary>Runs <paramref name="move"/> without taking the scrolling it causes for the reader's.</summary>
    public void Move(Action move)
    {
        _moving = true;
        try
        {
            move();
        }
        finally
        {
            _moving = false;
        }

        _lastOffset = _scroll?.OffsetY ?? 0;
    }

    private void Bind(ScrollController? scroll)
    {
        if (ReferenceEquals(_scroll, scroll)) return;
        if (_scroll is not null)
        {
            _scroll.Scrolled -= OnScrolled;
            _scroll.ScrollEnd -= OnScrollEnd;
        }

        _scroll = scroll;
        if (scroll is null) return;
        _lastOffset = scroll.OffsetY;
        scroll.Scrolled += OnScrolled;
        scroll.ScrollEnd += OnScrollEnd;
    }

    // Text, images and the keyboard all change the height at different times; every one of them ends in a layout.
    private void OnLayoutCompleted(UIRoot root)
    {
        Bind(findScroll());
        if (IsFollowing && _scroll is { IsScrolling: false }) MoveToEnd();
    }

    private void OnScrolled(ScrollEvent e)
    {
        if (_moving || _scroll is not { } scroll) return;
        var offset = scroll.OffsetY;
        var fromEnd = scroll.MaxOffset.Y - offset;

        // Content that shrinks also moves the offset up, but leaves it at the end.
        if (offset < _lastOffset - 0.5 && fromEnd > 1) SetFollowing(false);
        else if (offset > _lastOffset && fromEnd <= ResumeDistance) SetFollowing(true);
        _lastOffset = offset;
    }

    private void OnScrollEnd()
    {
        if (IsFollowing) MoveToEnd();
    }

    private void MoveToEnd()
    {
        if (_scroll is not { } scroll) return;
        var end = scroll.MaxOffset.Y;
        if (Math.Abs(end - scroll.OffsetY) > 0.5) Move(() => scroll.JumpTo(scroll.OffsetX, end));
    }

    private void SetFollowing(bool value)
    {
        if (IsFollowing == value) return;
        IsFollowing = value;
        followingChanged();
    }
}
