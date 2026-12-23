using Octopus.App.Composition;
using Octopus.Core.Usage;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    /// <summary>The budget circuit breaker shared by agent turns, delegations and the shell banner.</summary>
    public IUsageBudgetGuard? UsageBudget => AwAppHost.TryGetExisting<IUsageBudgetGuard>();
}
