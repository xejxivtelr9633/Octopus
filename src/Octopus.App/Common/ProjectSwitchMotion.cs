using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.App.Services;
using Octopus.Core.Projects;
using TKCode.Arc.Motion;

namespace Octopus.App.Common;

/// <summary>
/// Shared motion language for project switching across the workspace, project panel, right explorer panel,
/// and project rail. All transitions run through Arc's <see cref="MotionValue{T}"/> scheduler so they stay
/// frame-locked on the same tick and honor <see cref="ArcMotionLevel"/> (Full: bounce-free spring glide + fade,
/// Reduced: quick opacity-only fade, Off: immediate snap).
/// </summary>
internal static class ProjectSwitchMotion
{
    /// <summary>Bounce-free spring matching Octopus's panel and folder motion (ArcSpring.Settle, ~0.33 s).</summary>
    public const ArcSpring SwitchSpring = ArcSpring.Settle;

    /// <summary>Duration of opacity-only transitions under <see cref="ArcMotionLevel.Reduced"/>.</summary>
    public static readonly TimeSpan ReducedDuration = TimeSpan.FromMilliseconds(150);

    /// <summary>Vertical entry travel (px) for the incoming workspace dock layout.</summary>
    public const double WorkspaceEnterOffset = 16.0;

    /// <summary>Vertical entry travel (px) for the left project panel and right explorer panel.</summary>
    public const double SidePanelEnterOffset = 12.0;

    /// <summary>
    /// Computes the vertical switch direction matching the visual order of projects on the rail:
    /// <c>+1</c> when moving down the rail, <c>-1</c> when moving up, and <c>0</c> when order cannot be determined.
    /// </summary>
    public static int ResolveDirection(IProjectService? projects, string? previousProjectId, string? nextProjectId)
    {
        if (projects is null
            || string.IsNullOrEmpty(previousProjectId)
            || string.IsNullOrEmpty(nextProjectId)
            || string.Equals(previousProjectId, nextProjectId, StringComparison.Ordinal))
        {
            return 0;
        }

        var (prevIndex, nextIndex) = FindVisualOrderIndices(projects, previousProjectId, nextProjectId);
        if (prevIndex < 0 || nextIndex < 0 || prevIndex == nextIndex)
        {
            return 0;
        }

        return nextIndex > prevIndex ? 1 : -1;
    }

    /// <summary>Computes the vertical switch direction from an arbitrary ordered list of IDs.</summary>
    public static int ResolveDirection(IReadOnlyList<string> orderedIds, string? previousId, string? nextId)
    {
        if (string.IsNullOrEmpty(previousId)
            || string.IsNullOrEmpty(nextId)
            || string.Equals(previousId, nextId, StringComparison.Ordinal))
        {
            return 0;
        }

        var prevIndex = -1;
        var nextIndex = -1;
        for (var i = 0; i < orderedIds.Count; i++)
        {
            var id = orderedIds[i];
            if (prevIndex < 0 && string.Equals(id, previousId, StringComparison.Ordinal))
            {
                prevIndex = i;
            }
            if (nextIndex < 0 && string.Equals(id, nextId, StringComparison.Ordinal))
            {
                nextIndex = i;
            }
            if (prevIndex >= 0 && nextIndex >= 0)
            {
                break;
            }
        }

        if (prevIndex < 0 || nextIndex < 0 || prevIndex == nextIndex)
        {
            return 0;
        }

        return nextIndex > prevIndex ? 1 : -1;
    }

    private static (int PrevIndex, int NextIndex) FindVisualOrderIndices(IProjectService projects, string previousProjectId, string nextProjectId)
    {
        var activeDeviceKey = projects.ActiveDeviceKey;
        var groups = projects.Groups;
        var projectList = projects.Projects;

        // Fast path: no project groups exist, so visual order is simply visible projects followed by hidden projects.
        if (groups.Count == 0)
        {
            var visibleCount = 0;
            var hiddenCount = 0;
            var prevVisible = -1;
            var nextVisible = -1;
            var prevHidden = -1;
            var nextHidden = -1;
            for (var i = 0; i < projectList.Count; i++)
            {
                var project = projectList[i];
                if (!DeviceKeys.Matches(project, activeDeviceKey))
                {
                    continue;
                }
                if (project.IsHidden)
                {
                    if (prevHidden < 0 && string.Equals(project.Id, previousProjectId, StringComparison.Ordinal)) prevHidden = hiddenCount;
                    if (nextHidden < 0 && string.Equals(project.Id, nextProjectId, StringComparison.Ordinal)) nextHidden = hiddenCount;
                    hiddenCount++;
                }
                else
                {
                    if (prevVisible < 0 && string.Equals(project.Id, previousProjectId, StringComparison.Ordinal)) prevVisible = visibleCount;
                    if (nextVisible < 0 && string.Equals(project.Id, nextProjectId, StringComparison.Ordinal)) nextVisible = visibleCount;
                    visibleCount++;
                    if (prevVisible >= 0 && nextVisible >= 0)
                    {
                        return (prevVisible, nextVisible);
                    }
                }
            }
            var resolvedPrev = prevVisible >= 0 ? prevVisible : (prevHidden >= 0 ? visibleCount + prevHidden : -1);
            var resolvedNext = nextVisible >= 0 ? nextVisible : (nextHidden >= 0 ? visibleCount + nextHidden : -1);
            return (resolvedPrev, resolvedNext);
        }

        // Visual order matches ProjectRailViewModel: ungrouped visible projects, then grouped visible projects by group order, then hidden projects.
        var prevBucket = -1;
        var prevPos = -1;
        var nextBucket = -1;
        var nextPos = -1;
        var bucketCount = groups.Count + 2; // 0 = ungrouped, 1..groups.Count = grouped, groups.Count + 1 = hidden
        var counts = new int[bucketCount];

        for (var i = 0; i < projectList.Count; i++)
        {
            var project = projectList[i];
            if (!DeviceKeys.Matches(project, activeDeviceKey))
            {
                continue;
            }
            int bucket;
            if (project.IsHidden)
            {
                bucket = groups.Count + 1;
            }
            else if (project.GroupId is { } gid)
            {
                bucket = 0;
                for (var g = 0; g < groups.Count; g++)
                {
                    if (string.Equals(groups[g].Id, gid, StringComparison.Ordinal))
                    {
                        bucket = g + 1;
                        break;
                    }
                }
            }
            else
            {
                bucket = 0;
            }

            var pos = counts[bucket]++;
            if (prevBucket < 0 && string.Equals(project.Id, previousProjectId, StringComparison.Ordinal))
            {
                prevBucket = bucket;
                prevPos = pos;
            }
            if (nextBucket < 0 && string.Equals(project.Id, nextProjectId, StringComparison.Ordinal))
            {
                nextBucket = bucket;
                nextPos = pos;
            }
        }

        if (prevBucket < 0 || nextBucket < 0)
        {
            return (-1, -1);
        }

        var offset = 0;
        var prevIndex = -1;
        var nextIndex = -1;
        for (var b = 0; b < bucketCount; b++)
        {
            if (b == prevBucket) prevIndex = offset + prevPos;
            if (b == nextBucket) nextIndex = offset + nextPos;
            offset += counts[b];
        }
        return (prevIndex, nextIndex);
    }

    /// <summary>
    /// Animates a single content host entering after a project switch (fade + optional subtle directional vertical glide),
    /// clearing <see cref="Visual.RenderTransform"/> at rest so idle panels carry zero compositor-layer overhead.
    /// </summary>
    internal sealed class ContentEntranceTransition : IDisposable
    {
        private readonly Visual _owner;
        private readonly Control _target;
        private MotionValue<double>? _progress;
        private TranslateTransform? _translate;
        private int _generation;
        private double _startOffsetY;
        private bool _animateOffset;

        public ContentEntranceTransition(Visual owner, Control target)
        {
            _owner = owner;
            _target = target;
        }

        public bool IsAnimating { get; private set; }

        /// <summary>
        /// Starts a fresh entrance transition on the target control. The initial frame is applied synchronously and the
        /// spring/tween clock starts at <see cref="DispatcherPriority.Render"/> so synchronous sidebar/workspace rebuild
        /// layout work never consumes the opening frames of the animation.
        /// </summary>
        public void Play(int direction, double offset = SidePanelEnterOffset)
        {
            var level = ArcMotion.GetEffectiveLevel(_owner);
            if (level == ArcMotionLevel.Off)
            {
                CancelAndReset();
                return;
            }

            if (_progress is null)
            {
                _progress = new MotionValue<double>(_owner, 1.0, MotionVectors.Double);
                _progress.Changed += ApplyFrame;
            }

            var full = level == ArcMotionLevel.Full;
            var signedDirection = direction == 0 ? 1 : Math.Sign(direction);
            _animateOffset = full && offset > 0;
            _startOffsetY = _animateOffset ? signedDirection * offset : 0;

            if (_animateOffset)
            {
                _translate ??= new TranslateTransform();
                _target.RenderTransform = _translate;
            }
            else
            {
                _target.RenderTransform = null;
            }

            var generation = ++_generation;
            IsAnimating = true;
            _progress.Jump(0.0);
            ApplyFrame(0.0);

            var spec = full
                ? MotionSpec.Spring(SwitchSpring)
                : MotionSpec.Tween(ReducedDuration, ArcEasings.Enter);
            Dispatcher.UIThread.Post(() => RunAsync(generation, spec), DispatcherPriority.Render);
        }

        private async void RunAsync(int generation, MotionSpec spec)
        {
            if (generation != _generation || !IsAnimating || _progress is not { } progress)
            {
                return;
            }
            var arrived = await progress.AnimateTo(1.0, spec);
            if (arrived && generation == _generation)
            {
                Rest();
            }
        }

        /// <summary>Stops any running transition and immediately restores the target to rest.</summary>
        public void CancelAndReset()
        {
            _generation++;
            _progress?.Stop();
            Rest();
        }

        private void ApplyFrame(double value)
        {
            if (!IsAnimating)
            {
                return;
            }
            var t = Math.Clamp(value, 0.0, 1.0);
            _target.Opacity = t;
            if (_animateOffset && _translate is not null)
            {
                _translate.Y = _startOffsetY * (1.0 - t);
            }
        }

        private void Rest()
        {
            IsAnimating = false;
            _target.Opacity = 1.0;
            _target.RenderTransform = null;
            _translate?.Y = 0;
        }

        public void Dispose()
        {
            CancelAndReset();
            if (_progress is not null)
            {
                _progress.Changed -= ApplyFrame;
                _progress.Dispose();
                _progress = null;
            }
        }
    }
}
