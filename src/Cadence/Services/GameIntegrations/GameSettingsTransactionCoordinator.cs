using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services.GameIntegrations;

public sealed class GameSettingsTransactionCoordinator
{
    private readonly GameIntegrationRegistry _registry;
    private readonly ISettingsRecoveryStore? _recoveryStore;

    public GameSettingsTransactionCoordinator(
        GameIntegrationRegistry registry,
        ISettingsRecoveryStore? recoveryStore = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        _recoveryStore = recoveryStore;
    }

    public async Task<GameSettingsTransactionResult> ExecuteAsync(
        GameIdentity game,
        IReadOnlyList<GameSettingChange> changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(changes);

        (IGameIntegrationAdapter adapter, IntegrationCapabilityReport report) = _registry.Resolve(game);
        if (!report.Match.IsUsableMatch)
        {
            return new GameSettingsTransactionResult(
                Outcome: TransactionOutcome.RejectedUnsupported,
                Snapshot: null,
                ApplyResult: null,
                VerificationResult: null,
                RollbackResult: null,
                Summary: report.UnsupportedReason ?? report.Match.Reason);
        }

        if (changes.Count == 0)
        {
            return new GameSettingsTransactionResult(
                Outcome: TransactionOutcome.RejectedValidation,
                Snapshot: null,
                ApplyResult: null,
                VerificationResult: null,
                RollbackResult: null,
                Summary: "No setting changes were requested.");
        }

        string? validationError = ValidateChanges(report, changes);
        if (validationError is not null)
        {
            return new GameSettingsTransactionResult(
                Outcome: TransactionOutcome.RejectedValidation,
                Snapshot: null,
                ApplyResult: null,
                VerificationResult: null,
                RollbackResult: null,
                Summary: validationError);
        }

        GameSettingsSnapshot snapshot = await adapter.CaptureAsync(game, cancellationToken).ConfigureAwait(false);
        _recoveryStore?.SaveRecoveryRecord(new GameSettingsRecoveryRecord(
            SnapshotId: snapshot.SnapshotId,
            AdapterId: adapter.Id,
            GameExeName: game.ExeName,
            CreatedAtUtc: snapshot.CapturedAtUtc,
            Status: RestoreStatus.NoOp,
            Warning: "Active transaction snapshot pending restoration.",
            Snapshot: snapshot));

        ApplySettingsResult applyResult;
        try
        {
            applyResult = await adapter.ApplyAsync(game, changes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RestoreSettingsResult rollback = await SafeRestoreAsync(adapter, game, snapshot, cancellationToken).ConfigureAwait(false);
            TransactionOutcome outcome = rollback.Status == RestoreStatus.Failed
                ? TransactionOutcome.FailedAndRollbackFailed
                : TransactionOutcome.RolledBackAfterApplyFailure;
            return new GameSettingsTransactionResult(
                Outcome: outcome,
                Snapshot: snapshot,
                ApplyResult: new ApplySettingsResult(false, $"Apply threw: {ex.Message}", []),
                VerificationResult: null,
                RollbackResult: rollback,
                Summary: $"Apply failed ({ex.Message}); rollback status: {rollback.Status}.");
        }

        if (!applyResult.Succeeded)
        {
            RestoreSettingsResult rollback = await SafeRestoreAsync(adapter, game, snapshot, cancellationToken).ConfigureAwait(false);
            TransactionOutcome outcome = rollback.Status == RestoreStatus.Failed
                ? TransactionOutcome.FailedAndRollbackFailed
                : TransactionOutcome.RolledBackAfterApplyFailure;
            return new GameSettingsTransactionResult(
                Outcome: outcome,
                Snapshot: snapshot,
                ApplyResult: applyResult,
                VerificationResult: null,
                RollbackResult: rollback,
                Summary: $"Apply failed ({applyResult.Summary}); rollback status: {rollback.Status}.");
        }

        VerificationResult verifyResult;
        try
        {
            verifyResult = await adapter.VerifyAsync(game, changes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RestoreSettingsResult rollback = await SafeRestoreAsync(adapter, game, snapshot, cancellationToken).ConfigureAwait(false);
            TransactionOutcome outcome = rollback.Status == RestoreStatus.Failed
                ? TransactionOutcome.FailedAndRollbackFailed
                : TransactionOutcome.RolledBackAfterVerificationFailure;
            return new GameSettingsTransactionResult(
                Outcome: outcome,
                Snapshot: snapshot,
                ApplyResult: applyResult,
                VerificationResult: new VerificationResult(false, $"Verify threw: {ex.Message}", changes.Select(c => c.SettingKey).ToArray()),
                RollbackResult: rollback,
                Summary: $"Verification failed ({ex.Message}); rollback status: {rollback.Status}.");
        }

        if (!verifyResult.Verified)
        {
            RestoreSettingsResult rollback = await SafeRestoreAsync(adapter, game, snapshot, cancellationToken).ConfigureAwait(false);
            TransactionOutcome outcome = rollback.Status == RestoreStatus.Failed
                ? TransactionOutcome.FailedAndRollbackFailed
                : TransactionOutcome.RolledBackAfterVerificationFailure;
            return new GameSettingsTransactionResult(
                Outcome: outcome,
                Snapshot: snapshot,
                ApplyResult: applyResult,
                VerificationResult: verifyResult,
                RollbackResult: rollback,
                Summary: $"Verification failed ({verifyResult.Summary}); rollback status: {rollback.Status}.");
        }

        return new GameSettingsTransactionResult(
            Outcome: TransactionOutcome.AppliedAndVerified,
            Snapshot: snapshot,
            ApplyResult: applyResult,
            VerificationResult: verifyResult,
            RollbackResult: null,
            Summary: $"Applied and verified {applyResult.AppliedKeys.Count} setting(s) via '{adapter.Id}'.");
    }

    public Task<RestoreSettingsResult> RestoreSessionAsync(
        IGameIntegrationAdapter adapter,
        GameIdentity game,
        GameSettingsSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(snapshot);
        return SafeRestoreAsync(adapter, game, snapshot, cancellationToken);
    }

    private static string? ValidateChanges(
        IntegrationCapabilityReport report,
        IReadOnlyList<GameSettingChange> changes)
    {
        foreach (GameSettingChange change in changes)
        {
            if (string.IsNullOrWhiteSpace(change.SettingKey))
            {
                return "Setting key cannot be empty.";
            }

            IntegrationCapability? capability = report.Capabilities.FirstOrDefault(c => c.Kind == change.Capability);
            if (capability is null || !capability.IsSupported || capability.ApplicationMode == SettingApplicationMode.Unsupported)
            {
                return $"Capability '{change.Capability}' is not supported by adapter '{report.AdapterId}'.";
            }

            if (change.NumericValue is double numeric)
            {
                if (!double.IsFinite(numeric))
                {
                    return $"Setting '{change.SettingKey}' has a non-finite numeric value.";
                }

                if (capability.MinValue.HasValue && numeric < capability.MinValue.Value)
                {
                    return $"Setting '{change.SettingKey}' ({numeric}) is below minimum {capability.MinValue.Value}.";
                }

                if (capability.MaxValue.HasValue && numeric > capability.MaxValue.Value)
                {
                    return $"Setting '{change.SettingKey}' ({numeric}) exceeds maximum {capability.MaxValue.Value}.";
                }
            }
        }

        return null;
    }

    private async Task<RestoreSettingsResult> SafeRestoreAsync(
        IGameIntegrationAdapter adapter,
        GameIdentity game,
        GameSettingsSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        RestoreSettingsResult result;
        try
        {
            result = await adapter.RestoreAsync(game, snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = new RestoreSettingsResult(
                Status: RestoreStatus.Failed,
                Summary: $"Restore threw: {ex.Message}",
                RestoredKeys: [],
                ConflictedKeys: [],
                RecoveryRecordPersisted: false);
        }

        if (result.Status is RestoreStatus.Restored or RestoreStatus.NoOp)
        {
            _recoveryStore?.ClearRecoveryRecord(snapshot.SnapshotId);
            return result with { RecoveryRecordPersisted = false };
        }

        if (_recoveryStore is not null)
        {
            _recoveryStore.SaveRecoveryRecord(new GameSettingsRecoveryRecord(
                SnapshotId: snapshot.SnapshotId,
                AdapterId: adapter.Id,
                GameExeName: game.ExeName,
                CreatedAtUtc: snapshot.CapturedAtUtc,
                Status: result.Status,
                Warning: result.Summary,
                Snapshot: snapshot));
            return result with { RecoveryRecordPersisted = true };
        }

        return result;
    }
}
