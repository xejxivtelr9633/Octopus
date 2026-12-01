using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Motion;

namespace Octopus.App.Workspace;

/// <summary>
/// Drives smooth vsync rotation for every <see cref="ArcGlyph"/> displaying <see cref="Icon"/> — both in dock tab
/// strips and in the overflow tab-list popup — via a <see cref="RotateTransform"/> on Arc's <see cref="LiveLoop"/>.
/// Avoids mutating <see cref="DockPane.Icon"/> per frame (zero layout passes, zero discrete frame-step judder, and
/// phase-locked rotation everywhere).
/// </summary>
internal static class TabSpinnerMotion
{
    /// <summary>
    /// Single 270° open arc in a 24×24 viewBox centered at (12, 12) with radius 9.
    /// Assigned once to <see cref="DockPane.Icon"/> while a tab is working.
    /// </summary>
    internal static readonly Geometry Icon = Geometry.Parse("M12 21 A9 9 0 1 1 21 12");

    /// <summary>One full clockwise revolution in seconds.</summary>
    internal const double TurnDurationSeconds = 1.05;

    private static readonly ConditionalWeakTable<ArcGlyph, SpinnerBinding> Bindings = new();
    private static readonly HashSet<SpinnerBinding> Attached = [];
    private static readonly Stopwatch Clock = new();
    private static bool s_windowVisible = true;

    static TabSpinnerMotion()
    {
        ArcGlyph.DataProperty.Changed.AddClassHandler<ArcGlyph>(OnGlyphDataChanged);
    }

    internal static void SetWindowState(bool visible)
    {
        if (s_windowVisible == visible)
        {
            return;
        }
        s_windowVisible = visible;
        if (visible && Attached.Count > 0 && !Clock.IsRunning)
        {
            Clock.Start();
        }
        else if (!visible && Clock.IsRunning)
        {
            Clock.Stop();
        }
        if (Attached.Count > 0)
        {
            foreach (var binding in Attached.ToArray())
            {
                binding.SyncWindowState();
            }
        }
    }

    private static void OnGlyphDataChanged(ArcGlyph glyph, AvaloniaPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewValue, Icon))
        {
            Attach(glyph);
        }
        else if (ReferenceEquals(e.OldValue, Icon))
        {
            Detach(glyph);
        }
    }

    private static void Attach(ArcGlyph glyph)
    {
        if (Bindings.TryGetValue(glyph, out var existing))
        {
            existing.SyncWindowState();
            return;
        }
        Bindings.Add(glyph, new SpinnerBinding(glyph));
    }

    private static void Detach(ArcGlyph glyph)
    {
        if (Bindings.TryGetValue(glyph, out var existing))
        {
            Bindings.Remove(glyph);
            existing.Dispose();
        }
    }

    private static double CurrentAngle()
    {
        if (!Clock.IsRunning && s_windowVisible && Attached.Count > 0)
        {
            Clock.Start();
        }
        return (Clock.Elapsed.TotalSeconds % TurnDurationSeconds) / TurnDurationSeconds * 360.0;
    }

    private static void RegisterAttached(SpinnerBinding binding)
    {
        Attached.Add(binding);
        if (s_windowVisible && !Clock.IsRunning)
        {
            Clock.Start();
        }
    }

    private static void UnregisterAttached(SpinnerBinding binding)
    {
        Attached.Remove(binding);
        if (Attached.Count == 0 && Clock.IsRunning)
        {
            Clock.Stop();
        }
    }

    private sealed class SpinnerBinding : IDisposable
    {
        private readonly ArcGlyph _glyph;
        private readonly RotateTransform _rotate;
        private readonly LiveLoop _loop;
        private bool _disposed;

        public SpinnerBinding(ArcGlyph glyph)
        {
            _glyph = glyph;
            _rotate = new RotateTransform();
            _glyph.RenderTransformOrigin = RelativePoint.Center;
            _glyph.RenderTransform = _rotate;

            // Hook attachment before LiveLoop so s_attached and s_clock are ready before LiveLoop starts.
            _glyph.AttachedToVisualTree += OnAttachedToVisualTree;
            _glyph.DetachedFromVisualTree += OnDetachedFromVisualTree;

            if (_glyph.IsAttachedToVisualTree())
            {
                RegisterAttached(this);
            }

            _loop = new LiveLoop(glyph, Step)
            {
                MinimumLevel = ArcMotionLevel.Full,
                TracksViewport = true,
            };
            _loop.RunningChanged += OnRunningChanged;

            _rotate.Angle = CurrentAngle();
            SyncWindowState();
        }

        public void SyncWindowState()
        {
            if (_disposed)
            {
                return;
            }
            if (s_windowVisible)
            {
                _loop.Start();
            }
            else
            {
                _loop.Stop();
            }
        }

        private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            if (_disposed)
            {
                return;
            }
            RegisterAttached(this);
            _rotate.Angle = CurrentAngle();
            SyncWindowState();
        }

        private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        {
            UnregisterAttached(this);
        }

        private void OnRunningChanged(bool running)
        {
            if (_disposed)
            {
                return;
            }
            if (running)
            {
                _rotate.Angle = CurrentAngle();
            }
            else if (ArcMotion.GetEffectiveLevel(_glyph) != ArcMotionLevel.Full)
            {
                _rotate.Angle = 0.0;
            }
        }

        private bool Step(double dt)
        {
            if (_disposed || !s_windowVisible)
            {
                return false;
            }
            _rotate.Angle = CurrentAngle();
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _glyph.AttachedToVisualTree -= OnAttachedToVisualTree;
            _glyph.DetachedFromVisualTree -= OnDetachedFromVisualTree;
            _loop.RunningChanged -= OnRunningChanged;
            _loop.Dispose();
            UnregisterAttached(this);
            if (ReferenceEquals(_glyph.RenderTransform, _rotate))
            {
                _glyph.RenderTransform = null;
            }
        }
    }
}
