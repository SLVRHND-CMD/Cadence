using System.IO;
using System.Text.Json;
using Cadence.Models;
using Cadence.Services;
using Cadence.Services.GameIntegrations;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class GameIntegrationTests
{
    private sealed class FakeFileBackedAdapter : IGameIntegrationAdapter
    {
        private readonly string _configRoot;
        private readonly string _relativeFile;
        private readonly bool _forceVerifyFail;
        private readonly IntegrationMatchConfidence _matchConfidence;
        private string? _lastAppliedSha256;

        public FakeFileBackedAdapter(
            string id,
            string configRoot,
            string relativeFile = "GameUserSettings.ini",
            bool forceVerifyFail = false,
            IntegrationMatchConfidence matchConfidence = IntegrationMatchConfidence.Verified)
        {
            Id = id;
            _configRoot = configRoot;
            _relativeFile = relativeFile;
            _forceVerifyFail = forceVerifyFail;
            _matchConfidence = matchConfidence;
        }

        public string Id { get; }
        public string DisplayName => $"Fake Adapter ({Id})";
        public string Version => "1.0.0";
        public int CaptureCalls { get; private set; }
        public int ApplyCalls { get; private set; }
        public int RestoreCalls { get; private set; }

        public IntegrationMatchResult Match(GameIdentity game) =>
            new(Id, _matchConfidence, _matchConfidence == IntegrationMatchConfidence.Verified ? "Matched test fixture." : "No match.");

        public IntegrationCapabilityReport Inspect(GameIdentity game) =>
            new(
                AdapterId: Id,
                AdapterDisplayName: DisplayName,
                AdapterVersion: Version,
                Match: Match(game),
                Capabilities:
                [
                    new IntegrationCapability(
                        IntegrationCapabilityKind.DynamicInternalResolution,
                        IsSupported: true,
                        ApplicationMode: SettingApplicationMode.StagedForNextLaunch,
                        MinValue: 50.0,
                        MaxValue: 100.0)
                ]);

        public Task<GameSettingsSnapshot> CaptureAsync(GameIdentity game, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            string fullPath = Path.Combine(_configRoot, _relativeFile);
            string? content = File.Exists(fullPath) ? File.ReadAllText(fullPath) : null;
            string? sha = File.Exists(fullPath) ? ConfigBoundaryValidator.ComputeFileSha256(fullPath) : null;
            return Task.FromResult(new GameSettingsSnapshot(
                SnapshotId: "snap-1",
                AdapterId: Id,
                Game: game,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Entries: [new GameSettingEntry(_relativeFile, content, fullPath, sha)]));
        }

        public Task<ApplySettingsResult> ApplyAsync(
            GameIdentity game,
            IReadOnlyList<GameSettingChange> changes,
            CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            string newContent = string.Join('\n', changes.Select(c => $"{c.SettingKey}={c.ProposedValue}"));
            ConfigBoundaryValidator.WriteAllTextAtomic(_configRoot, _relativeFile, newContent);
            string fullPath = Path.Combine(_configRoot, _relativeFile);
            _lastAppliedSha256 = ConfigBoundaryValidator.ComputeFileSha256(fullPath);
            return Task.FromResult(new ApplySettingsResult(true, "Applied.", changes.Select(c => c.SettingKey).ToArray()));
        }

        public Task<VerificationResult> VerifyAsync(
            GameIdentity game,
            IReadOnlyList<GameSettingChange> expected,
            CancellationToken cancellationToken = default)
        {
            if (_forceVerifyFail)
            {
                return Task.FromResult(new VerificationResult(false, "Simulated verification mismatch.", expected.Select(c => c.SettingKey).ToArray()));
            }

            string fullPath = Path.Combine(_configRoot, _relativeFile);
            string actual = File.Exists(fullPath) ? File.ReadAllText(fullPath) : string.Empty;
            List<string> mismatched = [];
            foreach (GameSettingChange change in expected)
            {
                if (!actual.Contains($"{change.SettingKey}={change.ProposedValue}", StringComparison.Ordinal))
                {
                    mismatched.Add(change.SettingKey);
                }
            }

            return Task.FromResult(new VerificationResult(mismatched.Count == 0, mismatched.Count == 0 ? "Verified." : "Mismatch.", mismatched));
        }

        public Task<RestoreSettingsResult> RestoreAsync(
            GameIdentity game,
            GameSettingsSnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            RestoreCalls++;
            GameSettingEntry entry = snapshot.Entries[0];
            string fullPath = Path.Combine(_configRoot, entry.SettingKey);

            // Detect external user edits made after Cadence wrote the file.
            if (_lastAppliedSha256 is not null &&
                ConfigBoundaryValidator.HasExternalFileModification(fullPath, _lastAppliedSha256))
            {
                return Task.FromResult(new RestoreSettingsResult(
                    RestoreStatus.SkippedDueToUserEditConflict,
                    "External edit detected; preserving user's file.",
                    [],
                    [entry.SettingKey],
                    RecoveryRecordPersisted: true));
            }

            if (entry.OriginalValue is not null)
            {
                ConfigBoundaryValidator.WriteAllTextAtomic(_configRoot, entry.SettingKey, entry.OriginalValue);
            }

            return Task.FromResult(new RestoreSettingsResult(
                RestoreStatus.Restored,
                "Original file restored.",
                [entry.SettingKey],
                []));
        }
    }

    [Fact]
    public void IntegrationMatcher_RejectsGenericShippingExeWithoutTitleOrUserConfirmation()
    {
        var genericOnly = new GameIdentity("Game-Win64-Shipping.exe");
        Assert.True(IntegrationMatcher.IsGenericExecutableName(genericOnly.ExeName));
        Assert.False(IntegrationMatcher.CanTrustMatch(genericOnly, hasSpecificTitleOrPathEvidence: true));

        var withTitleId = new GameIdentity("Game-Win64-Shipping.exe", TitleId: "steam:12345");
        Assert.True(IntegrationMatcher.CanTrustMatch(withTitleId, hasSpecificTitleOrPathEvidence: true));

        var userConfirmed = new GameIdentity("Game-Win64-Shipping.exe", IsUserConfirmedMapping: true);
        Assert.True(IntegrationMatcher.CanTrustMatch(userConfirmed, hasSpecificTitleOrPathEvidence: false));
    }

    [Fact]
    public void GameIntegrationRegistry_BlocksProtectedExecutablesAndFallsBackToNoOp()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            var registry = new GameIntegrationRegistry();
            registry.Register(new FakeFileBackedAdapter("fake.one", temp.FullName));

            var (explorerAdapter, explorerReport) = registry.Resolve(new GameIdentity("explorer.exe"));
            Assert.Equal(NoOpGameIntegrationAdapter.AdapterId, explorerAdapter.Id);
            Assert.False(explorerReport.Match.IsUsableMatch);

            var (cadenceAdapter, _) = registry.Resolve(new GameIdentity("Cadence.exe"));
            Assert.Equal(NoOpGameIntegrationAdapter.AdapterId, cadenceAdapter.Id);

            var emptyRegistry = new GameIntegrationRegistry();
            var (fallbackAdapter, fallbackReport) = emptyRegistry.Resolve(new GameIdentity("MyGame.exe"));
            Assert.Equal(NoOpGameIntegrationAdapter.AdapterId, fallbackAdapter.Id);
            Assert.False(fallbackReport.Match.IsUsableMatch);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void GameIntegrationRegistry_AmbiguousMultipleVerifiedAdapters_FallsBackToNoOp()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            var registry = new GameIntegrationRegistry();
            registry.Register(new FakeFileBackedAdapter("fake.a", temp.FullName));
            registry.Register(new FakeFileBackedAdapter("fake.b", temp.FullName));

            var (adapter, report) = registry.Resolve(new GameIdentity("MyGame.exe"));
            Assert.Equal(NoOpGameIntegrationAdapter.AdapterId, adapter.Id);
            Assert.True(report.Match.IsAmbiguousExecutable);
            Assert.False(report.Match.IsUsableMatch);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionCoordinator_ValidChanges_CapturesAppliesVerifiesAndRestoresCleanly()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            string cfgPath = Path.Combine(temp.FullName, "GameUserSettings.ini");
            await File.WriteAllTextAsync(cfgPath, "ResolutionQuality=100");

            var adapter = new FakeFileBackedAdapter("fake.ue", temp.FullName);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var coordinator = new GameSettingsTransactionCoordinator(registry);
            var game = new GameIdentity("TestGame.exe");
            var changes = new[]
            {
                new GameSettingChange("ResolutionQuality", "80", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 80.0)
            };

            GameSettingsTransactionResult result = await coordinator.ExecuteAsync(game, changes);

            Assert.Equal(TransactionOutcome.AppliedAndVerified, result.Outcome);
            Assert.NotNull(result.Snapshot);
            Assert.Equal("ResolutionQuality=80", await File.ReadAllTextAsync(cfgPath));

            RestoreSettingsResult restored = await coordinator.RestoreSessionAsync(adapter, game, result.Snapshot);
            Assert.Equal(RestoreStatus.Restored, restored.Status);
            Assert.Equal("ResolutionQuality=100", await File.ReadAllTextAsync(cfgPath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionCoordinator_OutOfRangeOrUnsupportedCapability_RejectsBeforeCaptureOrApply()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            var adapter = new FakeFileBackedAdapter("fake.ue", temp.FullName);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var coordinator = new GameSettingsTransactionCoordinator(registry);
            var game = new GameIdentity("TestGame.exe");

            GameSettingsTransactionResult outOfRange = await coordinator.ExecuteAsync(
                game,
                [new GameSettingChange("ResolutionQuality", "20", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 20.0)]);
            Assert.Equal(TransactionOutcome.RejectedValidation, outOfRange.Outcome);

            GameSettingsTransactionResult unsupported = await coordinator.ExecuteAsync(
                game,
                [new GameSettingChange("MotionBlurAmount", "0.5", IntegrationCapabilityKind.NativeMotionBlur, NumericValue: 0.5)]);
            Assert.Equal(TransactionOutcome.RejectedValidation, unsupported.Outcome);

            Assert.Equal(0, adapter.CaptureCalls);
            Assert.Equal(0, adapter.ApplyCalls);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionCoordinator_VerificationFailure_RollsBackOriginalFileContent()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            string cfgPath = Path.Combine(temp.FullName, "GameUserSettings.ini");
            await File.WriteAllTextAsync(cfgPath, "ResolutionQuality=100");

            var adapter = new FakeFileBackedAdapter("fake.ue", temp.FullName, forceVerifyFail: true);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var coordinator = new GameSettingsTransactionCoordinator(registry);

            GameSettingsTransactionResult result = await coordinator.ExecuteAsync(
                new GameIdentity("TestGame.exe"),
                [new GameSettingChange("ResolutionQuality", "85", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 85.0)]);

            Assert.Equal(TransactionOutcome.RolledBackAfterVerificationFailure, result.Outcome);
            Assert.Equal(1, adapter.RestoreCalls);
            Assert.Equal("ResolutionQuality=100", await File.ReadAllTextAsync(cfgPath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionCoordinator_ExternalUserEditConflict_SkipsOverwriteAndReportsConflict()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        try
        {
            string cfgPath = Path.Combine(temp.FullName, "GameUserSettings.ini");
            await File.WriteAllTextAsync(cfgPath, "ResolutionQuality=100");

            var adapter = new FakeFileBackedAdapter("fake.ue", temp.FullName);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var coordinator = new GameSettingsTransactionCoordinator(registry);
            var game = new GameIdentity("TestGame.exe");

            GameSettingsTransactionResult applied = await coordinator.ExecuteAsync(
                game,
                [new GameSettingChange("ResolutionQuality", "80", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 80.0)]);
            Assert.Equal(TransactionOutcome.AppliedAndVerified, applied.Outcome);

            // User edits the file manually before session exit.
            await File.WriteAllTextAsync(cfgPath, "ResolutionQuality=72");

            RestoreSettingsResult restore = await coordinator.RestoreSessionAsync(adapter, game, applied.Snapshot!);
            Assert.Equal(RestoreStatus.SkippedDueToUserEditConflict, restore.Status);
            Assert.True(restore.RecoveryRecordPersisted);
            Assert.Equal("ResolutionQuality=72", await File.ReadAllTextAsync(cfgPath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ConfigBoundaryValidator_RejectsTraversalRootedAndSymlinkPaths()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-test-");
        DirectoryInfo outside = Directory.CreateTempSubdirectory("cadence-m3-outside-");
        try
        {
            Assert.False(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, "../escape.ini", out _, out _));
            Assert.False(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, "/etc/passwd", out _, out _));
            Assert.False(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, @"C:\outside.ini", out _, out _));
            Assert.False(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, "file.ini:stream", out _, out _));
            Assert.True(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, "Config/GameUserSettings.ini", out _, out _));

            string outsideFile = Path.Combine(outside.FullName, "secret.ini");
            File.WriteAllText(outsideFile, "secret=1");
            string linkPath = Path.Combine(temp.FullName, "linked.ini");
            try
            {
                File.CreateSymbolicLink(linkPath, outsideFile);
                Assert.False(ConfigBoundaryValidator.TryResolveSafeConfigPath(temp.FullName, "linked.ini", out _, out _));
            }
            catch (IOException)
            {
                // Skip symlink creation if platform policy forbids unprivileged symlinks.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip symlink creation if platform policy forbids unprivileged symlinks.
            }
        }
        finally
        {
            temp.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    // ---------------- M3 PR 2 (Reconciled): Recovery Persistence & Profile Preferences ----------------

    private sealed class ThrowingVerifyAdapter : IGameIntegrationAdapter
    {
        private readonly RestoreStatus _restoreStatus;
        public int RestoreCalls { get; private set; }

        public ThrowingVerifyAdapter(RestoreStatus restoreStatus)
        {
            _restoreStatus = restoreStatus;
        }

        public string Id => "fake.verify-throw";
        public string DisplayName => "Fake Verify Throw Adapter";
        public string Version => "1.0.0";

        public IntegrationMatchResult Match(GameIdentity game) =>
            new(Id, IntegrationMatchConfidence.Verified, "Matched.");

        public IntegrationCapabilityReport Inspect(GameIdentity game) =>
            new(
                AdapterId: Id,
                AdapterDisplayName: DisplayName,
                AdapterVersion: Version,
                Match: Match(game),
                Capabilities:
                [
                    new IntegrationCapability(
                        IntegrationCapabilityKind.DynamicInternalResolution,
                        IsSupported: true,
                        ApplicationMode: SettingApplicationMode.Live,
                        MinValue: 50.0,
                        MaxValue: 100.0)
                ]);

        public Task<GameSettingsSnapshot> CaptureAsync(GameIdentity game, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GameSettingsSnapshot(
                SnapshotId: "snap-throw",
                AdapterId: Id,
                Game: game,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Entries: [new GameSettingEntry("r.ScreenPercentage", "100")]));

        public Task<ApplySettingsResult> ApplyAsync(GameIdentity game, IReadOnlyList<GameSettingChange> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplySettingsResult(true, "Applied.", changes.Select(c => c.SettingKey).ToArray()));

        public Task<VerificationResult> VerifyAsync(GameIdentity game, IReadOnlyList<GameSettingChange> expected, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated verify boom.");

        public Task<RestoreSettingsResult> RestoreAsync(GameIdentity game, GameSettingsSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            RestoreCalls++;
            string summary = _restoreStatus == RestoreStatus.SkippedDueToUserEditConflict
                ? "User edited config externally."
                : "Simulated restore failure.";
            return Task.FromResult(new RestoreSettingsResult(_restoreStatus, summary, [], ["GameUserSettings.ini"]));
        }
    }

    [Fact]
    public void JsonSettingsRecoveryStore_RoundTripsAndClearsRecordsAtomically()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-pr2-");
        try
        {
            var store = new JsonSettingsRecoveryStore(temp.FullName);
            var snapshot = new GameSettingsSnapshot(
                SnapshotId: "snap-rt",
                AdapterId: "fake.ue",
                Game: new GameIdentity("Roundtrip.exe", TitleId: "steam:77"),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Entries: [new GameSettingEntry("ResolutionQuality", "100")]);
            var record = new GameSettingsRecoveryRecord(
                SnapshotId: snapshot.SnapshotId,
                AdapterId: snapshot.AdapterId,
                GameExeName: snapshot.Game.ExeName,
                CreatedAtUtc: snapshot.CapturedAtUtc,
                Status: RestoreStatus.Failed,
                Warning: "Manual restoration required.",
                Snapshot: snapshot);

            store.SaveRecoveryRecord(record);

            var reloaded = new JsonSettingsRecoveryStore(temp.FullName);
            GameSettingsRecoveryRecord? loaded = reloaded.LoadRecoveryRecord(snapshot.SnapshotId);
            Assert.NotNull(loaded);
            Assert.Equal(RestoreStatus.Failed, loaded.Status);
            Assert.Equal("Manual restoration required.", loaded.Warning);
            Assert.Single(reloaded.LoadAllRecoveryRecords());

            reloaded.ClearRecoveryRecord(snapshot.SnapshotId);
            Assert.Null(reloaded.LoadRecoveryRecord(snapshot.SnapshotId));
            Assert.Empty(reloaded.LoadAllRecoveryRecords());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TransactionCoordinator_WithRecoveryStore_PersistsActiveSnapshotAndClearsOnCleanRestore()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-pr2-");
        DirectoryInfo dataDir = Directory.CreateTempSubdirectory("cadence-m3-pr2-data-");
        try
        {
            string cfgPath = Path.Combine(temp.FullName, "GameUserSettings.ini");
            await File.WriteAllTextAsync(cfgPath, "ResolutionQuality=100");

            var adapter = new FakeFileBackedAdapter("fake.ue", temp.FullName);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var recoveryStore = new JsonSettingsRecoveryStore(dataDir.FullName);
            var coordinator = new GameSettingsTransactionCoordinator(registry, recoveryStore);
            var game = new GameIdentity("TestGame.exe");

            GameSettingsTransactionResult result = await coordinator.ExecuteAsync(
                game,
                [new GameSettingChange("ResolutionQuality", "80", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 80.0)]);

            Assert.Equal(TransactionOutcome.AppliedAndVerified, result.Outcome);
            Assert.NotNull(result.Snapshot);
            GameSettingsRecoveryRecord? activeRecord = recoveryStore.LoadRecoveryRecord(result.Snapshot.SnapshotId);
            Assert.NotNull(activeRecord);
            Assert.Equal(RestoreStatus.NoOp, activeRecord.Status);

            RestoreSettingsResult restored = await coordinator.RestoreSessionAsync(adapter, game, result.Snapshot);
            Assert.Equal(RestoreStatus.Restored, restored.Status);
            Assert.False(restored.RecoveryRecordPersisted);
            Assert.Null(recoveryStore.LoadRecoveryRecord(result.Snapshot.SnapshotId));
        }
        finally
        {
            temp.Delete(recursive: true);
            dataDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(RestoreStatus.SkippedDueToUserEditConflict, TransactionOutcome.RolledBackAfterVerificationFailure)]
    [InlineData(RestoreStatus.Failed, TransactionOutcome.FailedAndRollbackFailed)]
    public async Task TransactionCoordinator_WithRecoveryStore_PersistsWarningAndSetsFlagOnConflictOrVerifyException(
        RestoreStatus restoreStatus,
        TransactionOutcome expectedOutcome)
    {
        DirectoryInfo dataDir = Directory.CreateTempSubdirectory("cadence-m3-pr2-data-");
        try
        {
            var adapter = new ThrowingVerifyAdapter(restoreStatus);
            var registry = new GameIntegrationRegistry();
            registry.Register(adapter);
            var recoveryStore = new JsonSettingsRecoveryStore(dataDir.FullName);
            var coordinator = new GameSettingsTransactionCoordinator(registry, recoveryStore);

            GameSettingsTransactionResult result = await coordinator.ExecuteAsync(
                new GameIdentity("VerifyBoom.exe"),
                [new GameSettingChange("r.ScreenPercentage", "80", IntegrationCapabilityKind.DynamicInternalResolution, NumericValue: 80.0)]);

            Assert.Equal(expectedOutcome, result.Outcome);
            Assert.Equal(1, adapter.RestoreCalls);
            Assert.NotNull(result.RollbackResult);
            Assert.True(result.RollbackResult.RecoveryRecordPersisted);
            Assert.Contains("Verify threw", result.VerificationResult?.Summary);

            GameSettingsRecoveryRecord? persisted = recoveryStore.LoadRecoveryRecord("snap-throw");
            Assert.NotNull(persisted);
            Assert.Equal(restoreStatus, persisted.Status);
            Assert.False(string.IsNullOrWhiteSpace(persisted.Warning));
        }
        finally
        {
            dataDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void GameProfile_AdaptiveQualityAndInstrumentationDefaultsOff_AndClonePreservesFields()
    {
        var profile = new GameProfile();
        Assert.False(profile.EnableAdaptiveQuality);
        Assert.Equal(67.0, profile.AdaptiveMinScalePercent);
        Assert.Equal(100.0, profile.AdaptiveMaxScalePercent);
        Assert.Equal(string.Empty, profile.ConfirmedIntegrationAdapterId);
        Assert.False(profile.EnableGpuExecutionTimestamps);
        Assert.False(profile.EnableResourceInspector);

        profile.EnableAdaptiveQuality = true;
        profile.AdaptiveMinScalePercent = 65.0;
        profile.AdaptiveMaxScalePercent = 95.0;
        profile.ConfirmedIntegrationAdapterId = "cadence.ue.demo";
        profile.EnableGpuExecutionTimestamps = true;
        profile.EnableResourceInspector = true;

        GameProfile clone = profile.Clone();
        Assert.True(clone.EnableAdaptiveQuality);
        Assert.Equal(65.0, clone.AdaptiveMinScalePercent);
        Assert.Equal(95.0, clone.AdaptiveMaxScalePercent);
        Assert.Equal("cadence.ue.demo", clone.ConfirmedIntegrationAdapterId);
        Assert.True(clone.EnableGpuExecutionTimestamps);
        Assert.True(clone.EnableResourceInspector);
    }

    [Fact]
    public void ProfilePortabilityService_AdaptiveQualityImport_ForcesOptInOffClampsScaleAndSanitizesAdapterId()
    {
        var incoming = new GameProfile
        {
            ExeName = "SampleGame.exe",
            DisplayName = "Sample Game",
            ExePath = @"C:\Games\Sample\SampleGame.exe",
            EnableAdaptiveQuality = true,
            AdaptiveMinScalePercent = 20.0, // clamps to 50.0
            AdaptiveMaxScalePercent = 35.0, // clamps to >= min (50.0)
            ConfirmedIntegrationAdapterId = @"..\evil\adapter",
            EnableGpuExecutionTimestamps = true,
            EnableResourceInspector = true
        };

        string json = ProfilePortabilityService.ExportProfilesToJson([incoming]);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement exportedProfile = doc.RootElement.GetProperty("Profiles")[0];
        Assert.Equal(string.Empty, exportedProfile.GetProperty("ExePath").GetString());
        Assert.False(exportedProfile.TryGetProperty("AdaptiveMinRenderScalePercent", out _));
        Assert.False(exportedProfile.TryGetProperty("AdaptiveMaxRenderScalePercent", out _));

        List<GameProfile> target =
        [
            new GameProfile
            {
                ExeName = "ExistingGame.exe",
                DisplayName = "Existing Game",
                EnableAdaptiveQuality = false,
                AdaptiveMinScalePercent = 67.0,
                AdaptiveMaxScalePercent = 100.0,
                EnableGpuExecutionTimestamps = false,
                EnableResourceInspector = false
            }
        ];

        ProfileImportResult newImport = ProfilePortabilityService.ImportProfilesFromJson(json, target);
        Assert.Equal(1, newImport.ImportedCount);
        GameProfile imported = Assert.Single(target, p => p.ExeName == "SampleGame.exe");
        Assert.False(imported.EnableAdaptiveQuality);
        Assert.False(imported.EnableGpuExecutionTimestamps);
        Assert.False(imported.EnableResourceInspector);
        Assert.Equal(50.0, imported.AdaptiveMinScalePercent);
        Assert.Equal(50.0, imported.AdaptiveMaxScalePercent);
        Assert.Equal(string.Empty, imported.ConfirmedIntegrationAdapterId);

        // Importing onto an existing profile must not enable opt-in adaptive or instrumentation triggers.
        var updateIncoming = new GameProfile
        {
            ExeName = "ExistingGame.exe",
            DisplayName = "Existing Game",
            EnableAdaptiveQuality = true,
            AdaptiveMinScalePercent = 70.0,
            AdaptiveMaxScalePercent = 90.0,
            ConfirmedIntegrationAdapterId = "cadence.ue.verified",
            EnableGpuExecutionTimestamps = true,
            EnableResourceInspector = true
        };
        string updateJson = ProfilePortabilityService.ExportProfilesToJson([updateIncoming]);
        ProfileImportResult updateResult = ProfilePortabilityService.ImportProfilesFromJson(updateJson, target);
        Assert.Equal(1, updateResult.UpdatedCount);
        GameProfile updated = Assert.Single(target, p => p.ExeName == "ExistingGame.exe");
        Assert.False(updated.EnableAdaptiveQuality);
        Assert.False(updated.EnableGpuExecutionTimestamps);
        Assert.False(updated.EnableResourceInspector);
        Assert.Equal(70.0, updated.AdaptiveMinScalePercent);
        Assert.Equal(90.0, updated.AdaptiveMaxScalePercent);
        Assert.Equal("cadence.ue.verified", updated.ConfirmedIntegrationAdapterId);
    }

    [Fact]
    public void ConfigStore_LoadConfig_SanitizesConfirmedAdapterIdAndDefaultsInstrumentationOff()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cadence-m3-cfg-");
        try
        {
            string configPath = Path.Combine(temp.FullName, "config.json");
            const string json = """
                {
                  "Profiles": [
                    {
                      "ExeName": "legacy.exe",
                      "DisplayName": "Legacy",
                      "ConfirmedIntegrationAdapterId": "../bad/adapter"
                    },
                    {
                      "ExeName": "clean.exe",
                      "DisplayName": "Clean",
                      "ConfirmedIntegrationAdapterId": "cadence.ue.demo"
                    }
                  ]
                }
                """;
            File.WriteAllText(configPath, json);

            var store = new ConfigStore(temp.FullName);
            AppConfig loaded = store.LoadConfig();

            GameProfile legacy = Assert.Single(loaded.Profiles, p => p.ExeName == "legacy.exe");
            Assert.Equal(string.Empty, legacy.ConfirmedIntegrationAdapterId);
            Assert.False(legacy.EnableGpuExecutionTimestamps);
            Assert.False(legacy.EnableResourceInspector);

            GameProfile clean = Assert.Single(loaded.Profiles, p => p.ExeName == "clean.exe");
            Assert.Equal("cadence.ue.demo", clean.ConfirmedIntegrationAdapterId);
            Assert.False(clean.EnableGpuExecutionTimestamps);
            Assert.False(clean.EnableResourceInspector);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
