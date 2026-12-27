using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface IGameIntegrationAdapter
{
    string Id { get; }
    string DisplayName { get; }
    string Version { get; }

    IntegrationMatchResult Match(GameIdentity game);
    IntegrationCapabilityReport Inspect(GameIdentity game);
    Task<GameSettingsSnapshot> CaptureAsync(GameIdentity game, CancellationToken cancellationToken = default);
    Task<ApplySettingsResult> ApplyAsync(GameIdentity game, IReadOnlyList<GameSettingChange> changes, CancellationToken cancellationToken = default);
    Task<VerificationResult> VerifyAsync(GameIdentity game, IReadOnlyList<GameSettingChange> expected, CancellationToken cancellationToken = default);
    Task<RestoreSettingsResult> RestoreAsync(GameIdentity game, GameSettingsSnapshot snapshot, CancellationToken cancellationToken = default);
}
