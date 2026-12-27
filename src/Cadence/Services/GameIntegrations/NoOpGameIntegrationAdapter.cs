using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services.GameIntegrations;

public sealed class NoOpGameIntegrationAdapter : IGameIntegrationAdapter
{
    public const string AdapterId = "cadence.noop";
    public static NoOpGameIntegrationAdapter Instance { get; } = new();

    public string Id => AdapterId;
    public string DisplayName => "No-Op (Unsupported Game)";
    public string Version => "1.0.0";

    public IntegrationMatchResult Match(GameIdentity game) =>
        new(
            AdapterId: Id,
            Confidence: IntegrationMatchConfidence.None,
            Reason: "No verified game-specific integration matched this executable.");

    public IntegrationCapabilityReport Inspect(GameIdentity game) =>
        Inspect(game, "No verified game integration is available for this title.");

    public IntegrationCapabilityReport Inspect(GameIdentity game, string reason, bool isAmbiguous = false) =>
        new(
            AdapterId: Id,
            AdapterDisplayName: DisplayName,
            AdapterVersion: Version,
            Match: new IntegrationMatchResult(Id, IntegrationMatchConfidence.None, reason, isAmbiguous),
            Capabilities: [],
            UnsupportedReason: reason);

    public Task<GameSettingsSnapshot> CaptureAsync(GameIdentity game, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GameSettingsSnapshot(
            SnapshotId: Guid.NewGuid().ToString("N"),
            AdapterId: Id,
            Game: game,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Entries: []));

    public Task<ApplySettingsResult> ApplyAsync(
        GameIdentity game,
        IReadOnlyList<GameSettingChange> changes,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ApplySettingsResult(
            Succeeded: false,
            Summary: "No-op adapter does not modify game settings.",
            AppliedKeys: []));

    public Task<VerificationResult> VerifyAsync(
        GameIdentity game,
        IReadOnlyList<GameSettingChange> expected,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new VerificationResult(
            Verified: false,
            Summary: "No-op adapter has no applied settings to verify.",
            MismatchedKeys: expected.Select(c => c.SettingKey).ToArray()));

    public Task<RestoreSettingsResult> RestoreAsync(
        GameIdentity game,
        GameSettingsSnapshot snapshot,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new RestoreSettingsResult(
            Status: RestoreStatus.NoOp,
            Summary: "No settings were modified by the no-op adapter.",
            RestoredKeys: [],
            ConflictedKeys: []));
}
