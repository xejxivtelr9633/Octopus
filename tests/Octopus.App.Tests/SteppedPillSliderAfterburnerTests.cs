using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Octopus.App.Common;
using TKCode.Arc;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SteppedPillSliderAfterburnerTests
{
    private static readonly string[] EffortLabels = ["Low", "Medium", "High", "XHigh", "Max"];

    [AvaloniaFact]
    public void Detached_and_closed_popover_never_allocate_timer_or_particles_at_max()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 4,
            Width = 320,
        };

        // Detached slider at Max must stay completely dormant.
        Assert.True(slider.IsAtMaxStep);
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);

        var popover = new Popover
        {
            Trigger = new Avalonia.Controls.Button { Content = "Model" },
            Content = slider,
            IsOpen = false,
        };

        var window = new Window
        {
            Width = 480,
            Height = 320,
            Content = popover,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Popover not expanded: zero timer, zero particles.
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);

        // Expand popover: afterburner starts cleanly.
        popover.IsOpen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Collapse popover: timer stops and particle storage is immediately reclaimed.
        popover.IsOpen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
        Assert.Equal(0.0, slider.AfterburnerShockwave);

        window.Close();
    }

    [AvaloniaFact]
    public void Entering_max_ignites_afterburner_and_hiding_minimizing_or_detaching_reclaims_resources()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 2,
            Width = 320,
        };
        var host = new Panel { Children = { slider } };
        var window = new Window
        {
            Width = 480,
            Height = 200,
            Content = host,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Below Max: completely idle, no timer or particle list allocated.
        Assert.False(slider.IsAtMaxStep);
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);

        // Move to last step (Max): ignition shockwave + particles + timer activate.
        slider.SelectedIndex = 4;
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAtMaxStep);
        Assert.True(slider.IsAfterburnerTimerRunning);
        Assert.True(slider.HasAllocatedAfterburnerParticles);
        Assert.True(slider.ActiveAfterburnerParticleCount > 0);
        Assert.True(slider.AfterburnerShockwave > 0.0);

        // Hide ancestor panel: immediately stops timer and reclaims particle list + shockwave.
        host.IsVisible = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
        Assert.Equal(0.0, slider.AfterburnerShockwave);

        // Show ancestor panel again: resumes smoothly.
        host.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Minimize window: immediately stops timer and reclaims resources.
        window.WindowState = WindowState.Minimized;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);

        // Restore window: resumes smoothly.
        window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Detach from visual tree: stops timer and reclaims everything.
        window.Content = null;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
        Assert.Equal(0.0, slider.AfterburnerIntensity);

        window.Close();
    }

    [AvaloniaFact]
    public void Reduced_motion_disabled_afterburner_and_single_step_never_run_timer()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 4,
            Width = 320,
        };
        var window = new Window
        {
            Width = 480,
            Height = 200,
            Content = slider,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Reduced motion stops timer and reclaims particles while keeping static Max highlight.
        ArcMotion.SetLevel(window, ArcMotionLevel.Reduced);
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
        Assert.Equal(1.0, slider.AfterburnerIntensity);

        // Re-enable full motion -> resumes.
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        Dispatcher.UIThread.RunJobs();
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Disabling EnableMaxAfterburner stops timer and clears intensity.
        slider.EnableMaxAfterburner = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
        Assert.Equal(0.0, slider.AfterburnerIntensity);

        // Single-step slider never treats its sole step as Max.
        slider.EnableMaxAfterburner = true;
        slider.Labels = ["Only"];
        slider.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAtMaxStep);
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);

        window.Close();
    }

    [AvaloniaFact]
    public void Hidden_warmup_frame_is_pixel_identical_and_runs_once()
    {
        foreach (var appearance in new[] { ArcAppearance.Light, ArcAppearance.Dark })
        {
            ArcTheme.Apply(b => b.Appearance(appearance));
            var slider = new SteppedPillSlider
            {
                Labels = EffortLabels,
                SelectedIndex = 2,
                Width = 340,
            };
            var window = new Window
            {
                Width = 420,
                Height = 140,
                Content = slider,
            };
            ArcMotion.SetLevel(window, ArcMotionLevel.Full);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(slider.IsAfterburnerWarmedUp);

            var baseline = RenderPixels(window);

            slider.RequestAfterburnerWarmup();
            var warmed = RenderPixels(window);
            Assert.True(slider.IsAfterburnerWarmedUp);
            Assert.Equal(baseline, warmed);

            // Warm-up never starts the afterburner timer or allocates particles below Max.
            Assert.False(slider.IsAfterburnerTimerRunning);
            Assert.False(slider.HasAllocatedAfterburnerParticles);

            window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
    }

    private static byte[] RenderPixels(Window window)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(420, 140), new Vector(96, 96));
        bitmap.Render(window);
        var stride = 420 * 4;
        var buffer = new byte[stride * 140];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(buffer, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new Avalonia.PixelRect(0, 0, 420, 140), handle.AddrOfPinnedObject(), buffer.Length, stride);
        }
        finally
        {
            handle.Free();
        }
        return buffer;
    }

    [AvaloniaFact]
    public void Renders_afterburner_jet_in_light_and_dark_themes_without_error()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 2,
            Width = 340,
        };
        var window = new Window
        {
            Width = 420,
            Height = 140,
            Content = slider,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Trigger ignition into Max so shockwave, plasma jet, Mach diamonds & streak particles are all active.
        slider.SelectedIndex = 4;
        Dispatcher.UIThread.RunJobs();

        using var bitmap = new RenderTargetBitmap(new PixelSize(420, 140), new Vector(96, 96));

        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
        bitmap.Render(window);

        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
        bitmap.Render(window);

        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(slider.IsAfterburnerTimerRunning);
        Assert.False(slider.HasAllocatedAfterburnerParticles);
    }

    [Fact]
    public void Max_step_thumb_dynamics_jitter_squash_and_attenuate_properly()
    {
        // Below Max: strictly stationary.
        var idle = SteppedPillSlider.ComputeThumbDynamics(
            fi: 0.0, time: 1.2, dragBoost: 0.0, ignitionKick: 0.0, overdrag: 0.0,
            isHovering: false, isDragging: false, isWindowActive: true, reduceMotion: false);
        Assert.Equal(SteppedPillSlider.ThumbDynamics.Identity, idle);

        // Reduced motion: strictly stationary even under peak ignition and over-drag.
        var reduced = SteppedPillSlider.ComputeThumbDynamics(
            fi: 1.0, time: 1.2, dragBoost: 1.5, ignitionKick: 1.0, overdrag: 1.0,
            isHovering: true, isDragging: true, isWindowActive: true, reduceMotion: true);
        Assert.Equal(SteppedPillSlider.ThumbDynamics.Identity, reduced);

        // Steady Max: organic micro-tremor across time with area-preserving squash/stretch inside safe bounds.
        var maxOffsetX = 0f;
        var maxOffsetY = 0f;
        var sawChange = false;
        var first = SteppedPillSlider.ComputeThumbDynamics(
            fi: 1.0, time: 0.05, dragBoost: 0.0, ignitionKick: 0.0, overdrag: 0.0,
            isHovering: false, isDragging: false, isWindowActive: true, reduceMotion: false);
        for (var i = 0; i < 60; i++)
        {
            var d = SteppedPillSlider.ComputeThumbDynamics(
                fi: 1.0, time: 0.05 + i * 0.016, dragBoost: 0.0, ignitionKick: 0.0, overdrag: 0.0,
                isHovering: false, isDragging: false, isWindowActive: true, reduceMotion: false);
            maxOffsetX = MathF.Max(maxOffsetX, MathF.Abs(d.OffsetX));
            maxOffsetY = MathF.Max(maxOffsetY, MathF.Abs(d.OffsetY));
            Assert.InRange(d.ScaleX * d.ScaleY, 0.98f, 1.02f);
            if (MathF.Abs(d.OffsetX - first.OffsetX) > 0.25f) sawChange = true;
        }
        Assert.True(sawChange);
        Assert.InRange(maxOffsetX, 0.4f, 1.15f);
        Assert.InRange(maxOffsetY, 0.4f, 1.10f);

        // Inactive window attenuates tremor cleanly.
        var active = SteppedPillSlider.ComputeThumbDynamics(
            fi: 1.0, time: 0.37, dragBoost: 0.0, ignitionKick: 0.0, overdrag: 0.0,
            isHovering: false, isDragging: false, isWindowActive: true, reduceMotion: false);
        var inactive = SteppedPillSlider.ComputeThumbDynamics(
            fi: 1.0, time: 0.37, dragBoost: 0.0, ignitionKick: 0.0, overdrag: 0.0,
            isHovering: false, isDragging: false, isWindowActive: false, reduceMotion: false);
        Assert.True(MathF.Abs(inactive.OffsetX) < MathF.Abs(active.OffsetX));

        // Over-drag strain pushes elastically rightward and squashes horizontally against the end-stop.
        var strained = SteppedPillSlider.ComputeThumbDynamics(
            fi: 1.0, time: 0.1, dragBoost: 0.5, ignitionKick: 0.0, overdrag: 1.0,
            isHovering: true, isDragging: true, isWindowActive: true, reduceMotion: false);
        Assert.True(strained.OffsetX > 0.5f);
        Assert.InRange(strained.OffsetX, -3.2f, 4.0f);
        Assert.InRange(strained.OffsetY, -2.8f, 2.8f);
        Assert.True(strained.ScaleX < 1.0f);
        Assert.True(strained.ScaleY > 1.0f);
    }

    [AvaloniaFact]
    public void Keyboard_rev_at_max_triggers_recoil_and_sparks_without_changing_selection()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 4,
            Width = 340,
        };
        var window = new Window
        {
            Width = 420,
            Height = 160,
            Content = slider,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(4, slider.SelectedIndex);
        Assert.Equal(0.0, slider.AfterburnerIgnitionKick);

        slider.Focus();
        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(4, slider.SelectedIndex);
        Assert.True(slider.AfterburnerIgnitionKick > 0.4);
        Assert.True(slider.ActiveAfterburnerParticleCount > 0);
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Detaching clears recoil and over-drag state cleanly.
        window.Content = null;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0.0, slider.AfterburnerIgnitionKick);
        Assert.Equal(0.0, slider.AfterburnerOverdrag);
        Assert.False(slider.IsAfterburnerTimerRunning);

        window.Close();
    }

    [AvaloniaFact]
    public void Can_hit_test_and_drag_thumb_away_from_max_while_afterburner_is_active()
    {
        var slider = new SteppedPillSlider
        {
            Labels = EffortLabels,
            SelectedIndex = 4,
            Width = 320,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(20, 20, 0, 0),
        };
        var window = new Window
        {
            Width = 420,
            Height = 160,
            Content = slider,
        };
        ArcMotion.SetLevel(window, ArcMotionLevel.Full);
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.True(slider.IsAtMaxStep);
        Assert.True(slider.IsAfterburnerTimerRunning);

        // Hit-testing on the vibrating Max thumb (far right of track) must hit the slider itself.
        var maxThumbPoint = new Point(20 + 320 - 13, 20 + 14);
        Assert.Same(slider, window.InputHitTest(maxThumbPoint));

        // Drag from the Max thumb back to the far left and verify selection moves cleanly back to 0.
        window.MouseDown(maxThumbPoint, MouseButton.Left);
        Frames.Pump();
        window.MouseMove(new Point(20 + 160, 20 + 14));
        Frames.Pump();
        Assert.Equal(2, slider.SelectedIndex);

        window.MouseMove(new Point(20 + 13, 20 + 14));
        Frames.Pump();
        Assert.Equal(0, slider.SelectedIndex);

        window.MouseUp(new Point(20 + 13, 20 + 14), MouseButton.Left);
        Frames.Pump();
        Assert.Equal(0, slider.SelectedIndex);

        // Drag right back to Max (and slightly past into over-drag), release, and verify we can STILL drag back left!
        window.MouseDown(new Point(20 + 13, 20 + 14), MouseButton.Left);
        Frames.Pump();
        window.MouseMove(new Point(20 + 340, 20 + 14));
        Frames.Pump();
        Assert.Equal(4, slider.SelectedIndex);
        Assert.True(slider.AfterburnerOverdrag > 0.0);

        window.MouseUp(new Point(20 + 340, 20 + 14), MouseButton.Left);
        Frames.Pump();
        Assert.Equal(4, slider.SelectedIndex);

        // Now grab the Max thumb again and drag left: must still be draggable!
        Assert.Same(slider, window.InputHitTest(maxThumbPoint));
        window.MouseDown(maxThumbPoint, MouseButton.Left);
        Frames.Pump();
        window.MouseMove(new Point(20 + 100, 20 + 14));
        Frames.Pump();
        Assert.True(slider.SelectedIndex < 4);
        window.MouseUp(new Point(20 + 100, 20 + 14), MouseButton.Left);
        Frames.Pump();

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }
}
