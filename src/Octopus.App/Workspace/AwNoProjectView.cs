using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Welcome landing view shown inside <see cref="AwWorkspaceView"/> when no project exists on the current device.
/// 1:1 AwAUI counterpart of <c>NoProjectView</c>.
/// </summary>
public sealed class AwNoProjectView : Component
{
    public Action? OnNewProject { get; set; }

    public Action? OnOpenOnboarding { get; set; }

    public Action? OnStarOnGitHub { get; set; }

    protected override Node Build()
    {
        var children = new NodeList
        {
            new AwBrandLogoIcon { Alt = "Octopus", Size = 72 },
            new Text(AppLangResources.Get(AppLangResourceKind.WelcomeTitle))
            {
                Style = "font-size:var(--arc-type-lg);font-weight:600;color:var(--arc-foreground);",
            },
            new Text(AppLangResources.Get(AppLangResourceKind.WelcomeBody))
            {
                Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);max-width:380px;",
            },
            new ArcButton
            {
                Variant = ButtonVariant.Primary,
                Size = ControlSize.Medium,
                OnClick = _ => OnNewProject?.Invoke(),
                Rest = new AttributeDictionary { ["data-action"] = "welcome-new-project" },
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
            },
        };

        if (OnOpenOnboarding is not null)
        {
            children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnOpenOnboarding?.Invoke(),
                Rest = new AttributeDictionary { ["data-action"] = "welcome-open-onboarding" },
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.OnboardingOpenHint))],
            });
        }

        if (OnStarOnGitHub is not null)
        {
            children.Add(new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnStarOnGitHub?.Invoke(),
                Rest = new AttributeDictionary { ["data-action"] = "welcome-star-github" },
                Children =
                [
                    new Div
                    {
                        Style = "display:inline-flex;flex-direction:row;align-items:center;gap:6px;",
                        Children =
                        [
                            new Svg(ArcIcons.Star) { Style = "width:13px;height:13px;" },
                            new Text(AppLangResources.Get(AppLangResourceKind.StarOnGitHub)) { Style = "font-size:12px;" },
                        ],
                    },
                ],
            });
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;padding:24px;gap:12px;",
            Children = children,
        };
        root.Attributes["data-slot"] = "no-project-view";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNoProjectView o
        && (OnOpenOnboarding is not null) == (o.OnOpenOnboarding is not null)
        && (OnStarOnGitHub is not null) == (o.OnStarOnGitHub is not null);

    protected override void AdoptProps(Component other)
    {
        var o = (AwNoProjectView)other;
        OnNewProject = o.OnNewProject;
        OnOpenOnboarding = o.OnOpenOnboarding;
        OnStarOnGitHub = o.OnStarOnGitHub;
    }
}
