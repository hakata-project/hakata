using System.Threading;
using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>Thread-safe accumulator for paid usage and costs that have no history entry yet (language detection, failed or
/// cancelled runs, speech before any translation). The next saved entry takes them over; until then <see cref="History"/> stores them.</summary>
public sealed class PendingUsageLedger
{
    readonly Lock gate = new();
    double pendingCost;
    TokenUsage? pendingUsage;
    bool isUnsaved;

    public double Cost { get { lock (gate) return pendingCost; } }

    internal bool IsUnsaved { get { lock (gate) return isUnsaved; } }

    public void AddCost(double cost)
    {
        if (cost <= 0 || double.IsNaN(cost) || double.IsInfinity(cost)) return;
        lock (gate)
        {
            pendingCost += cost;
            isUnsaved = true;
        }
    }

    public void AddUsage(TokenUsage usage, ProviderRoute route)
    {
        var cost = Pricing.Cost(usage, route) ?? 0;
        if (usage.PromptTokens == 0 && usage.CompletionTokens == 0 && cost == 0) return;
        lock (gate)
        {
            pendingUsage = pendingUsage is { } held ? held.AddTokens(usage) : usage;
            pendingCost += cost;
            isUnsaved = true;
        }
    }

    public (TokenUsage? Usage, double Cost) Drain()
    {
        lock (gate)
        {
            var result = (pendingUsage, pendingCost);
            isUnsaved |= pendingUsage is not null || pendingCost > 0;
            pendingUsage = null;
            pendingCost = 0;
            return result;
        }
    }

    internal (TokenUsage? Usage, double Cost) TakeForSave()
    {
        lock (gate)
        {
            isUnsaved = false;
            return (pendingUsage, pendingCost);
        }
    }

    internal void MarkUnsaved()
    {
        lock (gate) isUnsaved = true;
    }

    internal void Restore(TokenUsage? usage, double cost)
    {
        lock (gate)
        {
            pendingUsage = usage;
            pendingCost = cost;
            isUnsaved = false;
        }
    }
}
