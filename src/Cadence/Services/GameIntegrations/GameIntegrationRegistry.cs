using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services.GameIntegrations;

public sealed class GameIntegrationRegistry
{
    private readonly List<IGameIntegrationAdapter> _adapters = [];
    private readonly HashSet<string> _adapterIds = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IGameIntegrationAdapter> RegisteredAdapters => _adapters;

    public void Register(IGameIntegrationAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (string.IsNullOrWhiteSpace(adapter.Id))
        {
            throw new ArgumentException("Adapter ID cannot be empty.", nameof(adapter));
        }

        if (string.Equals(adapter.Id, NoOpGameIntegrationAdapter.AdapterId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_adapterIds.Add(adapter.Id))
        {
            throw new InvalidOperationException($"Game integration adapter '{adapter.Id}' is already registered.");
        }

        _adapters.Add(adapter);
    }

    public (IGameIntegrationAdapter Adapter, IntegrationCapabilityReport Report) Resolve(GameIdentity game)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (string.IsNullOrWhiteSpace(game.ExeName) || IntegrationMatcher.IsProtectedExecutable(game))
        {
            const string reason = "Executable is empty or protected; game integrations are disabled.";
            return (NoOpGameIntegrationAdapter.Instance, NoOpGameIntegrationAdapter.Instance.Inspect(game, reason));
        }

        List<(IGameIntegrationAdapter Adapter, IntegrationMatchResult Match)> verified = [];
        foreach (IGameIntegrationAdapter adapter in _adapters)
        {
            IntegrationMatchResult match = adapter.Match(game);
            if (match.IsUsableMatch)
            {
                verified.Add((adapter, match));
            }
        }

        if (verified.Count == 1)
        {
            IGameIntegrationAdapter matched = verified[0].Adapter;
            return (matched, matched.Inspect(game));
        }

        if (verified.Count > 1)
        {
            string ids = string.Join(", ", verified.Select(v => v.Adapter.Id));
            string reason = $"Ambiguous match across multiple verified adapters ({ids}); refusing automatic action.";
            return (NoOpGameIntegrationAdapter.Instance,
                    NoOpGameIntegrationAdapter.Instance.Inspect(game, reason, isAmbiguous: true));
        }

        return (NoOpGameIntegrationAdapter.Instance, NoOpGameIntegrationAdapter.Instance.Inspect(game));
    }

    public IntegrationCapabilityReport Inspect(GameIdentity game) => Resolve(game).Report;
}
