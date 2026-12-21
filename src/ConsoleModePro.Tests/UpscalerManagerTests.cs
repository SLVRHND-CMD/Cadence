using System.IO;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class UpscalerManagerTests : IDisposable
{
    private readonly string _tempRoot;

    public UpscalerManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cmpro-upscaler-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure on locked handle.
        }
    }

    private string CreateSubDir(params string[] parts)
    {
        string path = Path.Combine([_tempRoot, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void InspectGame_DetectsUpscalers_AndFlagsAntiCheat()
    {
        string gameDir = CreateSubDir("game_inspect");
        string exePath = Path.Combine(gameDir, "SinglePlayerGame.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, "nvngx_dlss.dll"), "dlss");
        File.WriteAllText(Path.Combine(gameDir, "libxess.dll"), "xess");
        string binDir = CreateSubDir("game_inspect", "Engine", "Binaries");
        string ffxPath = Path.Combine(binDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(ffxPath, "orig-ffx");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile { ExeName = "SinglePlayerGame.exe", ExePath = exePath, DisplayName = "SP Game" };

        GameUpscalerInspection clean = manager.InspectGame(profile);
        Assert.True(clean.HasGameDirectory);
        Assert.True(clean.AmdDriverFsr4Detected);
        Assert.True(clean.HasDlssDll);
        Assert.True(clean.HasXeSsDll);
        Assert.Equal(ffxPath, clean.NativeFidelityFxDllPath);
        Assert.Empty(clean.DetectedAntiCheatFiles);

        string acDir = CreateSubDir("game_inspect", "EasyAntiCheat");
        File.WriteAllText(Path.Combine(acDir, "EasyAntiCheat_EOS.dll"), "eac");

        GameUpscalerInspection blocked = manager.InspectGame(profile);
        Assert.NotEmpty(blocked.DetectedAntiCheatFiles);
        Assert.Contains("Anti-cheat detected", blocked.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveOverrideDllPath_MatchesRx6000VariantsAndCustomDll()
    {
        string overridesRoot = CreateSubDir("fsr4_overrides");
        string r2Exact = Path.Combine(CreateSubDir("fsr4_overrides", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName);
        string r2Lossy = Path.Combine(CreateSubDir("fsr4_overrides", "r2", "lossy"), UpscalerManager.FidelityFxUpscalerDllName);
        string liteExact = Path.Combine(CreateSubDir("fsr4_overrides", "4.1.2l", "exact"), UpscalerManager.FidelityFxUpscalerDllName);
        string liteLossy = Path.Combine(CreateSubDir("fsr4_overrides", "4.1.2l", "lossy"), UpscalerManager.FidelityFxUpscalerDllName);
        string customDll = Path.Combine(CreateSubDir("custom"), "custom_fsr4.dll");

        File.WriteAllText(r2Exact, "r2e");
        File.WriteAllText(r2Lossy, "r2l");
        File.WriteAllText(liteExact, "le");
        File.WriteAllText(liteLossy, "ll");
        File.WriteAllText(customDll, "custom");

        var global = new GlobalSettings { Fsr4OverrideLibraryDirectory = overridesRoot };
        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile { ExeName = "game.exe" };

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact;
        Assert.Equal(r2Exact, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy;
        Assert.Equal(r2Lossy, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.LiteExact;
        Assert.Equal(liteExact, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.LiteLossy;
        Assert.Equal(liteLossy, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.CustomFile;
        profile.CustomFsr4DllPath = customDll;
        Assert.Equal(customDll, manager.ResolveOverrideDllPath(profile, global));
    }

    [Fact]
    public void ResolveOverrideDllPath_MatchesFlatUpstreamRx6000ArchiveLayout()
    {
        string archiveRoot = CreateSubDir("fsr4.1.2-cyboman-rx6000");
        string exact = Path.Combine(CreateSubDir("fsr4.1.2-cyboman-rx6000", "exact"), UpscalerManager.FidelityFxUpscalerDllName);
        string lossy = Path.Combine(CreateSubDir("fsr4.1.2-cyboman-rx6000", "lossy"), UpscalerManager.FidelityFxUpscalerDllName);
        string liteExact = Path.Combine(CreateSubDir("fsr4.1.2-cyboman-rx6000", "4.1.2l-exact"), UpscalerManager.FidelityFxUpscalerDllName);
        string liteLossy = Path.Combine(CreateSubDir("fsr4.1.2-cyboman-rx6000", "4.1.2l-lossy"), UpscalerManager.FidelityFxUpscalerDllName);

        File.WriteAllText(exact, "e");
        File.WriteAllText(lossy, "l");
        File.WriteAllText(liteExact, "le");
        File.WriteAllText(liteLossy, "ll");

        var global = new GlobalSettings { Fsr4OverrideLibraryDirectory = archiveRoot };
        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile { ExeName = "game.exe" };

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact;
        Assert.Equal(exact, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy;
        Assert.Equal(lossy, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.LiteExact;
        Assert.Equal(liteExact, manager.ResolveOverrideDllPath(profile, global));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.LiteLossy;
        Assert.Equal(liteLossy, manager.ResolveOverrideDllPath(profile, global));
    }

    [Fact]
    public void ApplyToGame_BlocksAntiCheatAndProtectedExecutables()
    {
        string gameDir = CreateSubDir("ac_game");
        string exePath = Path.Combine(gameDir, "acgame.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(CreateSubDir("ac_game", "BattlEye"), "BEClient_x64.dll"), "be");

        string optiDir = CreateSubDir("opti");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "opti");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var global = new GlobalSettings { OptiScalerLibraryDirectory = optiDir };

        UpscalerActionResult acResult = manager.ApplyToGame(new GameProfile
        {
            ExeName = "acgame.exe",
            ExePath = exePath,
            DisplayName = "AC Game",
            EnableOptiScaler = true
        }, global);

        Assert.False(acResult.Succeeded);
        Assert.Contains("anti-cheat", acResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(gameDir, "dxgi.dll")));

        UpscalerActionResult protectedResult = manager.ApplyToGame(new GameProfile
        {
            ExeName = "ConsoleModePro.exe",
            ExePath = Path.Combine(gameDir, "ConsoleModePro.exe"),
            EnableOptiScaler = true
        }, global);

        Assert.False(protectedResult.Succeeded);
    }

    [Fact]
    public void ApplyToGame_ReApply_AndRestoreGame_PreserveOriginalsAndRollBackCleanly()
    {
        string gameDir = CreateSubDir("sp_game");
        string exePath = Path.Combine(gameDir, "eldenring.exe");
        File.WriteAllText(exePath, "exe");

        string binDir = CreateSubDir("sp_game", "bin");
        string targetFfx = Path.Combine(binDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(targetFfx, "ORIG-FFX-BYTES");

        string optiDir = CreateSubDir("opti_lib");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTISCALER-DLL");

        string overridesRoot = CreateSubDir("ovr_lib");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_lib", "r2", "lossy"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-R2-LOSSY");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_lib", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-R2-EXACT");

        var global = new GlobalSettings
        {
            OptiScalerLibraryDirectory = optiDir,
            Fsr4OverrideLibraryDirectory = overridesRoot
        };
        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            ExePath = exePath,
            DisplayName = "Elden Ring",
            EnableOptiScaler = true,
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy
        };
        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);

        UpscalerActionResult apply1 = manager.ApplyToGame(profile, global);
        Assert.True(apply1.Succeeded);
        Assert.Equal("OPTISCALER-DLL", File.ReadAllText(Path.Combine(gameDir, "dxgi.dll")));
        Assert.True(File.Exists(Path.Combine(gameDir, "OptiScaler.ini")));
        Assert.Contains("Fsr4Update=true", File.ReadAllText(Path.Combine(gameDir, "OptiScaler.ini")));
        Assert.Equal("FSR4-R2-LOSSY", File.ReadAllText(targetFfx));
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(targetFfx + UpscalerManager.BackupSuffix));
        Assert.True(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));

        // Re-applying another variant must keep original backup intact!
        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact;
        UpscalerActionResult apply2 = manager.ApplyToGame(profile, global);
        Assert.True(apply2.Succeeded);
        Assert.Equal("FSR4-R2-EXACT", File.ReadAllText(targetFfx));
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(targetFfx + UpscalerManager.BackupSuffix));

        // Restore rolls back original DLL and cleans added OptiScaler/manifest/backup files.
        UpscalerActionResult restore = manager.RestoreGame(profile);
        Assert.True(restore.Succeeded);
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(targetFfx));
        Assert.False(File.Exists(targetFfx + UpscalerManager.BackupSuffix));
        Assert.False(File.Exists(Path.Combine(gameDir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(gameDir, "OptiScaler.ini")));
        Assert.False(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));
    }

    [Fact]
    public void ApplyToGame_FindsOptiScalerInNestedWrapperFolder()
    {
        string gameDir = CreateSubDir("nested_game");
        string exePath = Path.Combine(gameDir, "nested.exe");
        File.WriteAllText(exePath, "exe");

        string optiRoot = CreateSubDir("opti_nested");
        string innerDir = CreateSubDir("opti_nested", "OptiScaler_Release");
        File.WriteAllText(Path.Combine(innerDir, "OptiScaler.dll"), "OPTI-NESTED");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "nested.exe",
            ExePath = exePath,
            DisplayName = "Nested Game",
            EnableOptiScaler = true
        };

        UpscalerActionResult res = manager.ApplyToGame(profile, new GlobalSettings { OptiScalerLibraryDirectory = optiRoot });
        Assert.True(res.Succeeded);
        Assert.Equal("OPTI-NESTED", File.ReadAllText(Path.Combine(gameDir, "dxgi.dll")));
    }

    [Fact]
    public void ApplyToGame_RejectsEmptyOrMissingSourceDll_BeforeTouchingGameDirectory()
    {
        string gameDir = CreateSubDir("empty_src_game");
        string exePath = Path.Combine(gameDir, "spgame.exe");
        File.WriteAllText(exePath, "exe");
        string origFfx = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(origFfx, "ORIG-FFX-BYTES");

        string optiDir = CreateSubDir("opti_empty");
        File.WriteAllBytes(Path.Combine(optiDir, "OptiScaler.dll"), []);

        string overridesRoot = CreateSubDir("ovr_empty");
        string emptyOverride = Path.Combine(CreateSubDir("ovr_empty", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllBytes(emptyOverride, []);

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);

        // Case 1: 0-byte OptiScaler.dll must be rejected before modifying game directory.
        UpscalerActionResult emptyOptiResult = manager.ApplyToGame(
            new GameProfile
            {
                ExeName = "spgame.exe",
                ExePath = exePath,
                DisplayName = "SP Game",
                EnableOptiScaler = true
            },
            new GlobalSettings { OptiScalerLibraryDirectory = optiDir });

        Assert.False(emptyOptiResult.Succeeded);
        Assert.Contains("empty", emptyOptiResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(gameDir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(origFfx));

        // Case 2: 0-byte FSR 4 override DLL must be rejected before modifying game directory.
        UpscalerActionResult emptyOverrideResult = manager.ApplyToGame(
            new GameProfile
            {
                ExeName = "spgame.exe",
                ExePath = exePath,
                DisplayName = "SP Game",
                Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
            },
            new GlobalSettings { Fsr4OverrideLibraryDirectory = overridesRoot });

        Assert.False(emptyOverrideResult.Succeeded);
        Assert.Contains("empty", emptyOverrideResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(origFfx));
        Assert.False(File.Exists(origFfx + UpscalerManager.BackupSuffix));
        Assert.False(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));

        // Case 3: Missing custom FSR 4 DLL must be rejected before touching game directory.
        UpscalerActionResult missingCustomResult = manager.ApplyToGame(
            new GameProfile
            {
                ExeName = "spgame.exe",
                ExePath = exePath,
                DisplayName = "SP Game",
                Fsr4OverrideVariant = Fsr4OverrideVariant.CustomFile,
                CustomFsr4DllPath = Path.Combine(_tempRoot, "does_not_exist.dll")
            },
            new GlobalSettings());

        Assert.False(missingCustomResult.Succeeded);
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(origFfx));
        Assert.False(File.Exists(origFfx + UpscalerManager.BackupSuffix));
    }

    [Fact]
    public void ApplyToGame_ReDeployWithoutManifest_NeverOverwritesExistingOrigBackup()
    {
        string gameDir = CreateSubDir("redeploy_no_manifest");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        string targetFfx = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(targetFfx, "ORIGINAL-GAME-DLL");

        string overridesRoot = CreateSubDir("ovr_redeploy");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_redeploy", "r2", "lossy"), UpscalerManager.FidelityFxUpscalerDllName),
            "DEPLOY-V1-LOSSY");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_redeploy", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "DEPLOY-V2-EXACT");

        var global = new GlobalSettings { Fsr4OverrideLibraryDirectory = overridesRoot };
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Test Game",
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy
        };
        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);

        UpscalerActionResult first = manager.ApplyToGame(profile, global);
        Assert.True(first.Succeeded);
        Assert.Equal("DEPLOY-V1-LOSSY", File.ReadAllText(targetFfx));
        Assert.Equal("ORIGINAL-GAME-DLL", File.ReadAllText(targetFfx + UpscalerManager.BackupSuffix));

        // Simulate missing manifest before a second deploy over the already-deployed DLL.
        File.Delete(Path.Combine(gameDir, UpscalerManager.ManifestFileName));

        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact;
        UpscalerActionResult second = manager.ApplyToGame(profile, global);
        Assert.True(second.Succeeded);
        Assert.Equal("DEPLOY-V2-EXACT", File.ReadAllText(targetFfx));
        Assert.Equal("ORIGINAL-GAME-DLL", File.ReadAllText(targetFfx + UpscalerManager.BackupSuffix));

        // Restoring must recover the original game DLL, not DEPLOY-V1-LOSSY.
        UpscalerActionResult restore = manager.RestoreGame(profile);
        Assert.True(restore.Succeeded);
        Assert.Equal("ORIGINAL-GAME-DLL", File.ReadAllText(targetFfx));
        Assert.False(File.Exists(targetFfx + UpscalerManager.BackupSuffix));
    }

    [Fact]
    public void ApplyToGame_MidDeployFailure_RollsBackAllPartialChanges()
    {
        string gameDir = CreateSubDir("rollback_game");
        string exePath = Path.Combine(gameDir, "rollback.exe");
        File.WriteAllText(exePath, "exe");
        string targetFfx = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(targetFfx, "ORIG-FFX-BYTES");

        string optiDir = CreateSubDir("opti_rollback");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTISCALER-DLL");

        string overridesRoot = CreateSubDir("ovr_rollback");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_rollback", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-OVERRIDE");

        // Inject a failure when writing the override DLL (after dxgi.dll, OptiScaler.ini, and .cmpro.orig backup were written).
        var manager = new UpscalerManager(
            logger: null,
            amdDriverFsr4Probe: () => true,
            fileCopyAction: (src, dst, overwrite) =>
            {
                if (string.Equals(Path.GetFileName(dst), UpscalerManager.FidelityFxUpscalerDllName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Simulated disk write failure.");
                }
                File.Copy(src, dst, overwrite);
            });

        var profile = new GameProfile
        {
            ExeName = "rollback.exe",
            ExePath = exePath,
            DisplayName = "Rollback Game",
            EnableOptiScaler = true,
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
        };
        var global = new GlobalSettings
        {
            OptiScalerLibraryDirectory = optiDir,
            Fsr4OverrideLibraryDirectory = overridesRoot
        };

        UpscalerActionResult result = manager.ApplyToGame(profile, global);

        Assert.False(result.Succeeded);
        Assert.Contains("rolled back", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(gameDir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(gameDir, "OptiScaler.ini")));
        Assert.False(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));
        Assert.False(File.Exists(targetFfx + UpscalerManager.BackupSuffix));
        Assert.Equal("ORIG-FFX-BYTES", File.ReadAllText(targetFfx));
    }

    [Fact]
    public void RestoreGame_CorruptManifest_ReturnsClearErrorWithoutThrowing()
    {
        string gameDir = CreateSubDir("corrupt_manifest_game");
        string exePath = Path.Combine(gameDir, "corrupt.exe");
        File.WriteAllText(exePath, "exe");
        string ffxPath = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(ffxPath, "DEPLOYED-FFX");
        File.WriteAllText(ffxPath + UpscalerManager.BackupSuffix, "ORIG-FFX");
        File.WriteAllText(Path.Combine(gameDir, UpscalerManager.ManifestFileName), "{ \"Version\": 1, \"Files\": [ truncated...");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile { ExeName = "corrupt.exe", ExePath = exePath, DisplayName = "Corrupt Manifest Game" };

        UpscalerActionResult res = manager.RestoreGame(profile);

        Assert.False(res.Succeeded);
        Assert.Contains("corrupted", res.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(UpscalerManager.BackupSuffix, res.Message, StringComparison.OrdinalIgnoreCase);
        // Existing backup must remain intact for manual recovery.
        Assert.Equal("ORIG-FFX", File.ReadAllText(ffxPath + UpscalerManager.BackupSuffix));
    }

    [Fact]
    public void RestoreGame_MissingBackupFile_ReportsPartialRestoreClearlyWithoutThrowing()
    {
        string gameDir = CreateSubDir("missing_backup_game");
        string exePath = Path.Combine(gameDir, "partial.exe");
        File.WriteAllText(exePath, "exe");
        string targetFfx = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(targetFfx, "ORIG-FFX");

        string optiDir = CreateSubDir("opti_partial");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTISCALER-DLL");

        string overridesRoot = CreateSubDir("ovr_partial");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_partial", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-OVERRIDE");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "partial.exe",
            ExePath = exePath,
            DisplayName = "Partial Restore Game",
            EnableOptiScaler = true,
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
        };
        var global = new GlobalSettings
        {
            OptiScalerLibraryDirectory = optiDir,
            Fsr4OverrideLibraryDirectory = overridesRoot
        };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);

        // Simulate user or external tool deleting the .cmpro.orig backup.
        File.Delete(targetFfx + UpscalerManager.BackupSuffix);

        UpscalerActionResult restore = manager.RestoreGame(profile);

        Assert.False(restore.Succeeded);
        Assert.Contains("Partially restored", restore.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing backup", restore.Message, StringComparison.OrdinalIgnoreCase);
        // Non-backed-up deployed files (dxgi.dll, OptiScaler.ini) were still cleanly removed.
        Assert.False(File.Exists(Path.Combine(gameDir, "dxgi.dll")));
        Assert.False(File.Exists(Path.Combine(gameDir, "OptiScaler.ini")));
    }

    [Fact]
    public void VerifyGame_HealthyDeployment_ReturnsHealthyAndAllFilesOk()
    {
        string gameDir = CreateSubDir("verify_healthy");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string optiDir = CreateSubDir("opti_healthy");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTI-V1");

        string overridesRoot = CreateSubDir("ovr_healthy");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_healthy", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-V1");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Healthy Game",
            EnableOptiScaler = true,
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
        };
        var global = new GlobalSettings
        {
            OptiScalerLibraryDirectory = optiDir,
            Fsr4OverrideLibraryDirectory = overridesRoot
        };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);

        UpscalerVerificationReport report = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.Healthy, report.Health);
        Assert.True(report.HasManagedDeployment);
        Assert.False(report.NeedsRepair);
        Assert.NotEmpty(report.Files);
        Assert.All(report.Files, f => Assert.Equal(UpscalerFileVerificationStatus.Ok, f.Status));
    }

    [Fact]
    public void VerifyGame_MissingOrOverwrittenDll_ReturnsBrokenAndNeedsRepair()
    {
        string gameDir = CreateSubDir("verify_broken");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        string targetFfx = Path.Combine(gameDir, UpscalerManager.FidelityFxUpscalerDllName);
        File.WriteAllText(targetFfx, "ORIGINAL-GAME-FFX");

        string optiDir = CreateSubDir("opti_broken");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTI-V1");

        string overridesRoot = CreateSubDir("ovr_broken");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_broken", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-V1");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Broken Game",
            EnableOptiScaler = true,
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
        };
        var global = new GlobalSettings
        {
            OptiScalerLibraryDirectory = optiDir,
            Fsr4OverrideLibraryDirectory = overridesRoot
        };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);

        // Simulate a game patch deleting dxgi.dll and overwriting the FSR4 DLL with the original game DLL.
        File.Delete(Path.Combine(gameDir, "dxgi.dll"));
        File.WriteAllText(targetFfx, "ORIGINAL-GAME-FFX");

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.True(inspection.HasManagedDeployment);
        // OptiScaler.ini still exists in the folder so OptiScalerInstalled may see the ini,
        // but VerifyGame catches both missing dxgi.dll and overwritten FSR4 DLL accurately.
        UpscalerVerificationReport report = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.Broken, report.Health);
        Assert.True(report.NeedsRepair);
        Assert.Contains(report.Files, f =>
            f.RelativePath == "dxgi.dll" && f.Status == UpscalerFileVerificationStatus.Missing);
        Assert.Contains(report.Files, f =>
            f.RelativePath == UpscalerManager.FidelityFxUpscalerDllName &&
            f.Status == UpscalerFileVerificationStatus.Modified &&
            !f.IsUserConfig);

        // Also ensure InspectGame does not falsely treat OptiScaler as installed if only manifest remains.
        File.Delete(Path.Combine(gameDir, "OptiScaler.ini"));
        Assert.False(manager.InspectGame(profile).OptiScalerInstalled);
    }

    [Fact]
    public void VerifyGame_UserEditedOptiScalerIni_RemainsHealthyAndPreservesEdits()
    {
        string gameDir = CreateSubDir("verify_ini");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string optiDir = CreateSubDir("opti_ini");
        File.WriteAllText(Path.Combine(optiDir, "OptiScaler.dll"), "OPTI-V1");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "INI Game",
            EnableOptiScaler = true
        };
        var global = new GlobalSettings { OptiScalerLibraryDirectory = optiDir };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);
        File.AppendAllText(Path.Combine(gameDir, "OptiScaler.ini"), "\r\n# User tweak\r\n");

        UpscalerVerificationReport report = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.Healthy, report.Health);
        Assert.False(report.NeedsRepair);
        Assert.Contains(report.Files, f =>
            f.RelativePath == "OptiScaler.ini" &&
            f.Status == UpscalerFileVerificationStatus.Modified &&
            f.IsUserConfig);
    }

    [Fact]
    public void VerifyGame_NewerLibraryFile_ReturnsNeedsAttentionOutdated()
    {
        string gameDir = CreateSubDir("verify_outdated");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string optiDir = CreateSubDir("opti_outdated");
        string optiSource = Path.Combine(optiDir, "OptiScaler.dll");
        File.WriteAllText(optiSource, "OPTI-V1");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Outdated Game",
            EnableOptiScaler = true
        };
        var global = new GlobalSettings { OptiScalerLibraryDirectory = optiDir };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);

        // Simulate downloading a newer OptiScaler build into the library folder.
        File.WriteAllText(optiSource, "OPTI-V2-NEWER");

        UpscalerVerificationReport report = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.NeedsAttention, report.Health);
        Assert.True(report.NeedsRepair);
        Assert.Contains(report.Files, f =>
            f.RelativePath == "dxgi.dll" && f.Status == UpscalerFileVerificationStatus.Outdated);
    }

    [Fact]
    public void VerifyGame_ProfileDrift_ReturnsNeedsAttention()
    {
        string gameDir = CreateSubDir("verify_drift");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string overridesRoot = CreateSubDir("ovr_drift");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_drift", "r2", "exact"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-EXACT");
        File.WriteAllText(
            Path.Combine(CreateSubDir("ovr_drift", "r2", "lossy"), UpscalerManager.FidelityFxUpscalerDllName),
            "FSR4-LOSSY");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Drift Game",
            Fsr4OverrideVariant = Fsr4OverrideVariant.R2Exact
        };
        var global = new GlobalSettings { Fsr4OverrideLibraryDirectory = overridesRoot };

        Assert.True(manager.ApplyToGame(profile, global).Succeeded);

        // User changes profile preset without clicking Apply yet.
        profile.Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy;

        UpscalerVerificationReport report = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.NeedsAttention, report.Health);
        Assert.True(report.NeedsRepair);
        Assert.Contains("doesn't match", report.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerifyGame_CorruptManifest_ReturnsBroken()
    {
        string gameDir = CreateSubDir("verify_corrupt");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, UpscalerManager.ManifestFileName), "{ corrupt json");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Corrupt Game",
            EnableOptiScaler = true
        };

        UpscalerVerificationReport report = manager.VerifyGame(profile, new GlobalSettings());
        Assert.Equal(UpscalerVerificationHealth.Broken, report.Health);
        Assert.True(report.HasManagedDeployment);
        Assert.True(report.NeedsRepair);
    }

    [Fact]
    public void InspectGame_NativeDlssgWithoutManifest_DoesNotFlagManagedFrameGen()
    {
        string gameDir = CreateSubDir("fg_native_only");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, "nvngx_dlssg.dll"), "native");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Native FG" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.False(inspection.HasManagedFrameGenDll);
    }

    [Fact]
    public void InspectGame_ManifestWithoutOptiScaler_DoesNotFlagManagedFrameGen()
    {
        string gameDir = CreateSubDir("fg_no_opti");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(
            Path.Combine(gameDir, UpscalerManager.ManifestFileName),
            """
            {
              "Version": 1,
              "OptiScalerDeployed": false,
              "Files": [{ "RelativePath": "nvngx_dlssg.dll" }]
            }
            """);

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "No Opti" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.False(inspection.HasManagedFrameGenDll);
    }

    [Fact]
    public void InspectGame_ManifestWithOptiScalerAndFgDll_FlagsManagedFrameGen()
    {
        string gameDir = CreateSubDir("fg_managed");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(
            Path.Combine(gameDir, UpscalerManager.ManifestFileName),
            """
            {
              "Version": 1,
              "OptiScalerDeployed": true,
              "Files": [{ "RelativePath": "dlssg_to_fsr3_amd_is_better.dll" }]
            }
            """);

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Managed FG" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.True(inspection.HasManagedFrameGenDll);
    }

    [Fact]
    public void InspectGame_DetectsMultipleDlssDllsAndPopulatesList()
    {
        string gameDir = CreateSubDir("dlss_inspect");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, "nvngx_dlss.dll"), "dlss-sr");
        string subDir = Path.Combine(gameDir, "plugins");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "nvngx_dlssg.dll"), "dlss-fg");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "DLSS Game" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.True(inspection.HasDlssDll);
        Assert.NotNull(inspection.DetectedDlssDlls);
        Assert.Equal(2, inspection.DetectedDlssDlls.Count);
        Assert.Contains(inspection.DetectedDlssDlls, d => d.FileName == "nvngx_dlss.dll");
        Assert.Contains(inspection.DetectedDlssDlls, d => d.FileName == "nvngx_dlssg.dll");
        Assert.Contains("nvngx_dlss.dll", inspection.Summary);
    }

    [Fact]
    public void ApplyToGame_DlssSwap_BacksUpSwapsVerifiesAndRestores()
    {
        string gameDir = CreateSubDir("dlss_swap_game");
        string libDir = CreateSubDir("dlss_swap_lib");
        string exePath = Path.Combine(gameDir, "game.exe");
        string gameDlss = Path.Combine(gameDir, "nvngx_dlss.dll");
        string libDlss = Path.Combine(libDir, "nvngx_dlss.dll");

        File.WriteAllText(exePath, "exe");
        File.WriteAllText(gameDlss, "original-dlss-bytes");
        File.WriteAllText(libDlss, "new-dlss4-bytes");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "DLSS Swap Game",
            EnableDlssSwap = true
        };
        var global = new GlobalSettings { DlssLibraryDirectory = libDir };

        UpscalerActionResult apply = manager.ApplyToGame(profile, global);
        Assert.True(apply.Succeeded, apply.Message);
        Assert.Equal("new-dlss4-bytes", File.ReadAllText(gameDlss));
        Assert.True(File.Exists(gameDlss + UpscalerManager.BackupSuffix));
        Assert.Equal("original-dlss-bytes", File.ReadAllText(gameDlss + UpscalerManager.BackupSuffix));

        UpscalerVerificationReport verify = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.Healthy, verify.Health);
        Assert.False(verify.NeedsRepair);

        UpscalerActionResult restore = manager.RestoreGame(profile);
        Assert.True(restore.Succeeded, restore.Message);
        Assert.Equal("original-dlss-bytes", File.ReadAllText(gameDlss));
        Assert.False(File.Exists(gameDlss + UpscalerManager.BackupSuffix));
    }

    [Fact]
    public void ApplyToGame_DlssSwap_BlockedWhenAntiCheatPresent()
    {
        string gameDir = CreateSubDir("dlss_ac_game");
        string libDir = CreateSubDir("dlss_ac_lib");
        string exePath = Path.Combine(gameDir, "game.exe");

        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, "nvngx_dlss.dll"), "original");
        File.WriteAllText(Path.Combine(gameDir, "EasyAntiCheat_EOS.dll"), "ac");
        File.WriteAllText(Path.Combine(libDir, "nvngx_dlss.dll"), "updated");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "AC Game",
            EnableDlssSwap = true
        };
        var global = new GlobalSettings { DlssLibraryDirectory = libDir };

        UpscalerActionResult apply = manager.ApplyToGame(profile, global);
        Assert.False(apply.Succeeded);
        Assert.Contains("anti-cheat", apply.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("original", File.ReadAllText(Path.Combine(gameDir, "nvngx_dlss.dll")));
    }

    [Fact]
    public void InspectGame_OptiScalerCompatibility_BlockedWhenAntiCheatPresent()
    {
        string gameDir = CreateSubDir("opti_compat_blocked");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, "nvngx_dlss.dll"), "dlss");
        File.WriteAllText(Path.Combine(gameDir, "EasyAntiCheat_EOS.dll"), "ac");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "AC Game" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.Equal(OptiScalerCompatibility.Blocked, inspection.OptiScalerCompatibility);
        Assert.Contains("anti-cheat", inspection.OptiScalerGuidance, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("nvngx_dlss.dll", "DLSS")]
    [InlineData("libxess.dll", "XeSS")]
    [InlineData("amd_fidelityfx_upscaler_dx12.dll", "FSR 3.1")]
    public void InspectGame_OptiScalerCompatibility_LikelySupportedWhenUpscalerDllPresent(string dllName, string expectedLabel)
    {
        string gameDir = CreateSubDir($"opti_compat_ok_{dllName.Replace('.', '_')}");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(gameDir, dllName), "dll");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Upscaler Game" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.Equal(OptiScalerCompatibility.LikelySupported, inspection.OptiScalerCompatibility);
        Assert.Contains(expectedLabel, inspection.OptiScalerGuidance);
    }

    [Fact]
    public void InspectGame_OptiScalerCompatibility_UnlikelyWhenNoUpscalerDllPresent()
    {
        string gameDir = CreateSubDir("opti_compat_none");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Old Game" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.Equal(OptiScalerCompatibility.Unlikely, inspection.OptiScalerCompatibility);
        Assert.Contains("probably won't work", inspection.OptiScalerGuidance, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public void InspectGame_SkipsSymlinkedSubdirectoryContainingExternalDlls()
    {
        string gameDir = CreateSubDir("game_symlink_scan");
        string externalDir = CreateSubDir("external_dlls");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        File.WriteAllText(Path.Combine(externalDir, "nvngx_dlss.dll"), "external-dlss");

        string linkDir = Path.Combine(gameDir, "linked_bin");
        if (!TryCreateDirectorySymlink(linkDir, externalDir))
        {
            return;
        }

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Symlink Game" };

        GameUpscalerInspection inspection = manager.InspectGame(profile);
        Assert.False(inspection.HasDlssDll);
        Assert.Empty(inspection.DetectedDlssDlls ?? []);
    }

    [Theory]
    [InlineData(@"..\outside.dll", @"..\outside.dll.cmpro.orig")]
    [InlineData("nvngx_dlss.dll", @"..\outside.dll.cmpro.orig")]
    [InlineData("nvngx_dlss.dll:evilstream", "nvngx_dlss.dll.cmpro.orig")]
    [InlineData(@"C:\Windows\System32\nvngx_dlss.dll", "nvngx_dlss.dll.cmpro.orig")]
    [InlineData("/etc/passwd", "nvngx_dlss.dll.cmpro.orig")]
    public void VerifyAndRestore_RejectUnsafeManifestPathsWithoutTouchingExternalFiles(
        string unsafeRelativePath,
        string unsafeBackupPath)
    {
        string gameDir = CreateSubDir($"unsafe_manifest_{Guid.NewGuid():N}");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        string externalPath = Path.Combine(_tempRoot, "outside.dll");
        string externalBackup = Path.Combine(_tempRoot, "outside.dll.cmpro.orig");
        File.WriteAllText(externalPath, "keep-external");
        File.WriteAllText(externalBackup, "keep-backup");

        string manifestJson = $$"""
        {
          "OptiScalerDeployed": false,
          "DlssDeployed": true,
          "Files": [
            {
              "RelativePath": {{System.Text.Json.JsonSerializer.Serialize(unsafeRelativePath)}},
              "HadOriginal": true,
              "BackupRelativePath": {{System.Text.Json.JsonSerializer.Serialize(unsafeBackupPath)}},
              "DeployedSha256": "0000"
            }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(gameDir, UpscalerManager.ManifestFileName), manifestJson);

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var global = new GlobalSettings();
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Unsafe Manifest Game" };

        UpscalerVerificationReport verify = manager.VerifyGame(profile, global);
        Assert.Equal(UpscalerVerificationHealth.Broken, verify.Health);
        Assert.Contains(verify.Files, f => f.Status == UpscalerFileVerificationStatus.Corrupt);

        UpscalerActionResult restore = manager.RestoreGame(profile);
        Assert.False(restore.Succeeded);
        Assert.Equal("keep-external", File.ReadAllText(externalPath));
        Assert.Equal("keep-backup", File.ReadAllText(externalBackup));
    }

    [Fact]
    public void VerifyAndRestore_RejectManifestPathsRedirectedThroughSymlink()
    {
        string gameDir = CreateSubDir("symlink_manifest_game");
        string externalDir = CreateSubDir("symlink_manifest_external");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        string extTarget = Path.Combine(externalDir, "nvngx_dlss.dll");
        string extBackup = Path.Combine(externalDir, "nvngx_dlss.dll.cmpro.orig");
        File.WriteAllText(extTarget, "ext-target-original");
        File.WriteAllText(extBackup, "ext-backup-original");

        string linkedSubdir = Path.Combine(gameDir, "bin");
        if (!TryCreateDirectorySymlink(linkedSubdir, externalDir))
        {
            return;
        }

        string relTarget = Path.Combine("bin", "nvngx_dlss.dll");
        string relBackup = Path.Combine("bin", "nvngx_dlss.dll.cmpro.orig");
        string manifestJson = $$"""
        {
          "OptiScalerDeployed": false,
          "DlssDeployed": true,
          "Files": [
            {
              "RelativePath": {{System.Text.Json.JsonSerializer.Serialize(relTarget)}},
              "HadOriginal": true,
              "BackupRelativePath": {{System.Text.Json.JsonSerializer.Serialize(relBackup)}},
              "DeployedSha256": "0000"
            }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(gameDir, UpscalerManager.ManifestFileName), manifestJson);

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => false);
        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "Redirected Game" };

        UpscalerVerificationReport verify = manager.VerifyGame(profile, new GlobalSettings());
        Assert.Equal(UpscalerVerificationHealth.Broken, verify.Health);

        UpscalerActionResult restore = manager.RestoreGame(profile);
        Assert.False(restore.Succeeded);
        Assert.Equal("ext-target-original", File.ReadAllText(extTarget));
        Assert.Equal("ext-backup-original", File.ReadAllText(extBackup));
    }

    [Fact]
    public void ApplyToGame_RollsBackAndPreservesPreExistingBackup_WhenSymlinkTargetEncountered()
    {
        string gameDir = CreateSubDir("apply_rollback_symlink");
        string optiLib = CreateSubDir("apply_rollback_opti");
        string externalDir = CreateSubDir("apply_rollback_external");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string origDxgi = Path.Combine(gameDir, "dxgi.dll");
        string preExistingBackup = origDxgi + UpscalerManager.BackupSuffix;
        File.WriteAllText(origDxgi, "previous-dxgi");
        File.WriteAllText(preExistingBackup, "original-cmpro-backup");

        File.WriteAllText(Path.Combine(optiLib, "OptiScaler.dll"), "new-opti");
        File.WriteAllText(Path.Combine(optiLib, "fakenvapi.dll"), "new-fakenvapi");

        string extFake = Path.Combine(externalDir, "fakenvapi.dll");
        File.WriteAllText(extFake, "external-fakenvapi");
        if (!TryCreateFileSymlink(Path.Combine(gameDir, "fakenvapi.dll"), extFake))
        {
            return;
        }

        var manager = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "Rollback Game",
            EnableOptiScaler = true
        };
        var global = new GlobalSettings { OptiScalerLibraryDirectory = optiLib };

        UpscalerActionResult result = manager.ApplyToGame(profile, global);
        Assert.False(result.Succeeded);
        Assert.Equal("previous-dxgi", File.ReadAllText(origDxgi));
        Assert.Equal("original-cmpro-backup", File.ReadAllText(preExistingBackup));
        Assert.Equal("external-fakenvapi", File.ReadAllText(extFake));
    }

    [Fact]
    public void TryResolveSafeGamePath_AllowsNormalInFolderPaths_AndRejectsEscapes()
    {
        string gameDir = CreateSubDir("safe_path_checks");
        string subDir = CreateSubDir("safe_path_checks", "Engine", "Binaries");
        string validFile = Path.Combine(subDir, "nvngx_dlss.dll");
        File.WriteAllText(validFile, "ok");

        Assert.True(UpscalerManager.TryResolveSafeGamePath(
            gameDir,
            Path.Combine("Engine", "Binaries", "nvngx_dlss.dll"),
            requireRelativeInput: true,
            out string resolved,
            out string? err));
        Assert.Null(err);
        Assert.Equal(Path.GetFullPath(validFile), resolved);

        Assert.False(UpscalerManager.TryResolveSafeGamePath(gameDir, "", requireRelativeInput: true, out _, out _));
        Assert.False(UpscalerManager.TryResolveSafeGamePath(gameDir, "../outside.dll", requireRelativeInput: true, out _, out _));
        Assert.False(UpscalerManager.TryResolveSafeGamePath(gameDir, "sub/../../outside.dll", requireRelativeInput: true, out _, out _));
        Assert.False(UpscalerManager.TryResolveSafeGamePath(gameDir, "nvngx_dlss.dll:ads", requireRelativeInput: true, out _, out _));
        Assert.False(UpscalerManager.TryResolveSafeGamePath(gameDir, @"C:\evil.dll", requireRelativeInput: true, out _, out _));
    }

    [Fact]
    public void CompareDlssVersions_HandlesUpgradeSameDowngradeCommaAndUnknown()
    {
        Assert.Equal(DlssVersionComparison.Upgrade, UpscalerManager.CompareDlssVersions("3.5.0.0", "3.10.2.0"));
        Assert.Equal(DlssVersionComparison.Upgrade, UpscalerManager.CompareDlssVersions("3, 7, 10, 0", "3.7.20.0"));
        Assert.Equal(DlssVersionComparison.Same, UpscalerManager.CompareDlssVersions("3.7.20", "3.7.20.0"));
        Assert.Equal(DlssVersionComparison.Downgrade, UpscalerManager.CompareDlssVersions("3.10.2.0", "3.7.20.0"));
        Assert.Equal(DlssVersionComparison.Unknown, UpscalerManager.CompareDlssVersions("unknown", "3.7.20.0"));
        Assert.Equal(DlssVersionComparison.Unknown, UpscalerManager.CompareDlssVersions("3.7.20.0", ""));
        Assert.Equal(DlssVersionComparison.Unknown, UpscalerManager.CompareDlssVersions("invalid", "3.7.20.0"));
    }

    [Fact]
    public void PreviewDlssSwap_ReportsVersionsWarningsBackupStatusAndIncompleteSet()
    {
        string gameDir = CreateSubDir("dlss_preview_game");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");

        string gameSr = Path.Combine(gameDir, "nvngx_dlss.dll");
        string gameFg = Path.Combine(gameDir, "nvngx_dlssg.dll");
        string gameRr = Path.Combine(gameDir, "nvngx_dlssd.dll");
        File.WriteAllText(gameSr, "game-sr");
        File.WriteAllText(gameFg, "game-fg");
        File.WriteAllText(gameRr, "game-rr");
        File.WriteAllText(gameSr + UpscalerManager.BackupSuffix, "orig-sr-backup");

        string libDir = CreateSubDir("dlss_preview_lib");
        string libSr = Path.Combine(libDir, "nvngx_dlss.dll");
        string libFg = Path.Combine(libDir, "nvngx_dlssg.dll");
        File.WriteAllText(libSr, "lib-sr");
        File.WriteAllText(libFg, "lib-fg");
        // Intentionally omit nvngx_dlssd.dll to verify incomplete-set detection.

        var versionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [gameSr] = "3.7.0.0",
            [libSr] = "3.10.0.0",   // Upgrade
            [gameFg] = "3.8.0.0",
            [libFg] = "3.5.0.0",    // Downgrade
            [gameRr] = "unknown"    // Missing replacement
        };

        var manager = new UpscalerManager(
            logger: null,
            amdDriverFsr4Probe: () => false,
            fileCopyAction: null,
            manifestWriteAction: null,
            fileVersionReader: path => versionMap.GetValueOrDefault(path, "unknown"));

        var profile = new GameProfile { ExeName = "game.exe", ExePath = exePath, DisplayName = "DLSS Preview Game", EnableDlssSwap = true };
        var global = new GlobalSettings { DlssLibraryDirectory = libDir };

        DlssSwapPreview preview = manager.PreviewDlssSwap(profile, global);

        Assert.True(preview.HasGameDirectory);
        Assert.True(preview.HasDlssLibraryDirectory);
        Assert.False(preview.BlockedByAntiCheat);
        Assert.True(preview.IsIncompleteSet);
        Assert.Equal(2, preview.MatchedSwapCount);
        Assert.Equal(1, preview.MissingReplacementCount);
        Assert.Contains("do not prove compatibility", preview.CompatibilityNote, StringComparison.OrdinalIgnoreCase);

        DlssSwapPlanItem sr = Assert.Single(preview.Items, i => i.FileName == "nvngx_dlss.dll");
        Assert.Equal(DlssVersionComparison.Upgrade, sr.VersionComparison);
        Assert.True(sr.HasExistingBackup);
        Assert.True(sr.WillSwap);
        Assert.Contains("keep existing .cmpro.orig backup", sr.ActionSummary);

        DlssSwapPlanItem fg = Assert.Single(preview.Items, i => i.FileName == "nvngx_dlssg.dll");
        Assert.Equal(DlssVersionComparison.Downgrade, fg.VersionComparison);
        Assert.False(fg.HasExistingBackup);
        Assert.Contains("create .cmpro.orig backup", fg.ActionSummary);
        Assert.Contains("Downgrade warning", fg.Warning, StringComparison.OrdinalIgnoreCase);

        DlssSwapPlanItem rr = Assert.Single(preview.Items, i => i.FileName == "nvngx_dlssd.dll");
        Assert.Equal(DlssVersionComparison.MissingReplacement, rr.VersionComparison);
        Assert.False(rr.WillSwap);

        Assert.Contains(preview.Warnings, w => w.Contains("Incomplete DLSS DLL set", StringComparison.OrdinalIgnoreCase));

        // Unknown version triggers version warning
        versionMap[libSr] = "unknown";
        DlssSwapPreview unknownPreview = manager.PreviewDlssSwap(profile, global);
        DlssSwapPlanItem srUnknown = Assert.Single(unknownPreview.Items, i => i.FileName == "nvngx_dlss.dll");
        Assert.Equal(DlssVersionComparison.Unknown, srUnknown.VersionComparison);
        Assert.Contains("could not compare", srUnknown.Warning, StringComparison.OrdinalIgnoreCase);

        // Anti-cheat blocks swapping while still returning honest note/warnings
        string acDir = CreateSubDir("dlss_preview_game", "EasyAntiCheat");
        File.WriteAllText(Path.Combine(acDir, "EasyAntiCheat_EOS.dll"), "eac");
        DlssSwapPreview blockedPreview = manager.PreviewDlssSwap(profile, global);
        Assert.True(blockedPreview.BlockedByAntiCheat);
        Assert.All(blockedPreview.Items, item => Assert.False(item.WillSwap));
    }

    [Fact]
    public void ApplyToGame_MultiDlssMidSwapFailure_RollsBackWithoutMixedSet()
    {
        string gameDir = CreateSubDir("dlss_rollback_game");
        string exePath = Path.Combine(gameDir, "game.exe");
        File.WriteAllText(exePath, "exe");
        string gameSr = Path.Combine(gameDir, "nvngx_dlss.dll");
        string gameFg = Path.Combine(gameDir, "nvngx_dlssg.dll");
        File.WriteAllText(gameSr, "ORIG-SR");
        File.WriteAllText(gameFg, "ORIG-FG");

        string libDir = CreateSubDir("dlss_rollback_lib");
        File.WriteAllText(Path.Combine(libDir, "nvngx_dlss.dll"), "NEW-SR");
        File.WriteAllText(Path.Combine(libDir, "nvngx_dlssg.dll"), "NEW-FG");

        int deployWrites = 0;
        var manager = new UpscalerManager(
            logger: null,
            amdDriverFsr4Probe: () => false,
            fileCopyAction: (src, dst, overwrite) =>
            {
                if (overwrite)
                {
                    deployWrites++;
                    if (deployWrites == 2)
                    {
                        throw new IOException("Simulated second DLSS DLL copy failure.");
                    }
                }
                File.Copy(src, dst, overwrite);
            });

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            ExePath = exePath,
            DisplayName = "DLSS Rollback Game",
            EnableDlssSwap = true
        };
        var global = new GlobalSettings { DlssLibraryDirectory = libDir };

        UpscalerActionResult result = manager.ApplyToGame(profile, global);
        Assert.False(result.Succeeded);
        Assert.Contains("rolled back", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ORIG-SR", File.ReadAllText(gameSr));
        Assert.Equal("ORIG-FG", File.ReadAllText(gameFg));
        Assert.False(File.Exists(gameSr + UpscalerManager.BackupSuffix));
        Assert.False(File.Exists(gameFg + UpscalerManager.BackupSuffix));
        Assert.False(File.Exists(Path.Combine(gameDir, UpscalerManager.ManifestFileName)));
    }
}
