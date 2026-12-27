namespace Cadence.Models;

public enum IntegrationMatchConfidence
{
    None = 0,
    Unconfirmed = 1,
    Verified = 2
}

public enum SettingApplicationMode
{
    Unsupported = 0,
    StagedForNextLaunch = 1,
    RequiresRestart = 2,
    Live = 3
}

public enum IntegrationCapabilityKind
{
    DynamicInternalResolution = 0,
    RenderScaleBounds = 1,
    NativeMotionBlur = 2,
    UpscalerMode = 3,
    SelectedGraphicsQuality = 4,
    FrameGenerationMetadata = 5
}

public sealed record GameIdentity(
    string ExeName,
    string? NormalizedExePath = null,
    string? TitleId = null,
    string? DisplayName = null,
    string? BuildVersion = null,
    string? EngineFamily = null,
    string? EngineVersion = null,
    bool IsUserConfirmedMapping = false);

public sealed record IntegrationMatchResult(
    string AdapterId,
    IntegrationMatchConfidence Confidence,
    string Reason,
    bool IsAmbiguousExecutable = false)
{
    public bool IsUsableMatch => Confidence == IntegrationMatchConfidence.Verified;
}

public sealed record IntegrationCapability(
    IntegrationCapabilityKind Kind,
    bool IsSupported,
    SettingApplicationMode ApplicationMode,
    double? MinValue = null,
    double? MaxValue = null,
    string? Notes = null);

public sealed record IntegrationCapabilityReport(
    string AdapterId,
    string AdapterDisplayName,
    string AdapterVersion,
    IntegrationMatchResult Match,
    IReadOnlyList<IntegrationCapability> Capabilities,
    string? UnsupportedReason = null)
{
    public bool Supports(IntegrationCapabilityKind kind) =>
        Capabilities.Any(c => c.Kind == kind && c.IsSupported);
}

public sealed record GameSettingChange(
    string SettingKey,
    string ProposedValue,
    IntegrationCapabilityKind Capability,
    double? NumericValue = null);

public sealed record GameSettingEntry(
    string SettingKey,
    string? OriginalValue,
    string? SourceFilePath = null,
    string? OriginalFileSha256 = null,
    DateTimeOffset? OriginalFileLastWriteUtc = null);

public sealed record GameSettingsSnapshot(
    string SnapshotId,
    string AdapterId,
    GameIdentity Game,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<GameSettingEntry> Entries);

public sealed record ApplySettingsResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> AppliedKeys,
    bool RequiresRestart = false);

public sealed record VerificationResult(
    bool Verified,
    string Summary,
    IReadOnlyList<string> MismatchedKeys);

public enum RestoreStatus
{
    Restored = 0,
    NoOp = 1,
    SkippedDueToUserEditConflict = 2,
    Failed = 3
}

public sealed record RestoreSettingsResult(
    RestoreStatus Status,
    string Summary,
    IReadOnlyList<string> RestoredKeys,
    IReadOnlyList<string> ConflictedKeys,
    bool RecoveryRecordPersisted = false);

public enum TransactionOutcome
{
    AppliedAndVerified = 0,
    RejectedUnsupported = 1,
    RejectedValidation = 2,
    RolledBackAfterApplyFailure = 3,
    RolledBackAfterVerificationFailure = 4,
    FailedAndRollbackFailed = 5
}

public sealed record GameSettingsTransactionResult(
    TransactionOutcome Outcome,
    GameSettingsSnapshot? Snapshot,
    ApplySettingsResult? ApplyResult,
    VerificationResult? VerificationResult,
    RestoreSettingsResult? RollbackResult,
    string Summary);

public sealed record GameSettingsRecoveryRecord(
    string SnapshotId,
    string AdapterId,
    string GameExeName,
    DateTimeOffset CreatedAtUtc,
    RestoreStatus Status,
    string Warning,
    GameSettingsSnapshot Snapshot);
