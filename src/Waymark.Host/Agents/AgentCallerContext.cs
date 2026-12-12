using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>
/// The agent grant behind the tool call running on this async flow, when a background agent makes it. <see cref="Waymark.Host.Mcp.ToolPipeline"/>
/// sets it from the caller's verified bearer before the tool runs and clears it after, so the agents tool knows which task asks without trusting
/// an argument. Null for every other client and outside a call.
/// </summary>
public sealed class AgentCallerContext
{
    private static readonly AsyncLocal<AgentGrant?> Current = new();

    public AgentGrant? Grant => Current.Value;

    /// <summary>Sets the grant for this async flow and what it awaits; dispose the result to restore the previous one.</summary>
    public IDisposable Enter(AgentGrant? grant)
    {
        var previous = Current.Value;
        Current.Value = grant;
        return new Scope(previous);
    }

    private sealed class Scope(AgentGrant? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Current.Value = previous;
            }
        }
    }
}
