using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class NativeEngineServiceTests
{
    private sealed class FakeNativeIpcStore : INativeIpcStore
    {
        public bool IsInitialized { get; private set; }
        public NativeIpcBlock Current { get; private set; }
        public List<NativeIpcBlock> Writes { get; } = [];

        public bool TryInitialize(IAppLogger logger)
        {
            IsInitialized = true;
            return true;
        }

        public NativeIpcBlock Read() => Current;

        public void Write(in NativeIpcBlock block)
        {
            Current = block;
            Writes.Add(block);
        }

        public void Dispose() { }
    }

    [Fact]
    public void AttachAndConfigure_WhenHookDllMissing_DoesNotWriteActiveTargetToIpc()
    {
        var ipcStore = new FakeNativeIpcStore();
        bool injectCalled = false;

        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\Missing\ConsoleModePro.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => false,
            findProcessIdentity: _ => (4242u, 123456789L),
            injectDll: (uint _, string _, out string error) =>
            {
                injectCalled = true;
                error = "Should not be invoked";
                return false;
            },
            isProcessAlive: (_, _) => true);

        int writesAfterInit = ipcStore.Writes.Count;
        Assert.Equal(0u, ipcStore.Current.TargetPid);

        NativeAttachResult result = service.AttachAndConfigure(
            "test_game.exe",
            new RationalFps(40, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.ForceFlipModel);

        Assert.False(result.Succeeded);
        Assert.Equal(4242u, result.TargetPid);
        Assert.Contains("not found", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(injectCalled);
        Assert.Equal(writesAfterInit, ipcStore.Writes.Count);
        Assert.Equal(0u, ipcStore.Current.TargetPid);
    }

    [Fact]
    public void AttachAndConfigure_WhenInjectionFails_RollsBackActiveIpcTargetToZero()
    {
        var ipcStore = new FakeNativeIpcStore();
        uint pidObservedDuringInjection = 0;

        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\ConsoleModePro.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (4242u, 123456789L),
            injectDll: (uint _, string _, out string error) =>
            {
                pidObservedDuringInjection = ipcStore.Current.TargetPid;
                error = "Simulated OpenProcess failure";
                return false;
            },
            isProcessAlive: (_, _) => true);

        NativeAttachResult result = service.AttachAndConfigure(
            "test_game.exe",
            new RationalFps(40, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.ForceFlipModel);

        Assert.False(result.Succeeded);
        Assert.Equal(4242u, result.TargetPid);
        Assert.Equal("Simulated OpenProcess failure", result.Message);
        Assert.Equal(4242u, pidObservedDuringInjection);
        Assert.Equal(0u, ipcStore.Current.TargetPid);
        Assert.Equal(0u, ipcStore.Current.TargetFpsNum);
        Assert.Equal(0u, ipcStore.Current.Flags);
        Assert.False(service.UpdateActiveConfig(new RationalFps(60, 1), NativePacingMode.BusyWait, NativeFeatureFlags.None));
    }

    [Theory]
    [InlineData("LosslessScaling.exe")]
    [InlineData("losslessscaling.exe")]
    [InlineData("LOSSLESSscaling.EXE")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Lossless Scaling\LosslessScaling.exe")]
    [InlineData("/games/tools/losslessscaling.exe")]
    [InlineData("\"C:\\Tools\\LosslessScaling.exe\"")]
    [InlineData("")]
    [InlineData("Global")]
    [InlineData("ConsoleModePro.exe")]
    [InlineData("ConsoleMode.exe")]
    [InlineData("explorer.exe")]
    [InlineData("dwm.exe")]
    [InlineData("csrss.exe")]
    [InlineData("lsass.exe")]
    [InlineData("winlogon.exe")]
    [InlineData("services.exe")]
    public void CheckProtectedExecutable_BlocksProtectedExecutablesAndVariants(string exeName)
    {
        Assert.True(NativeEngineService.CheckProtectedExecutable(exeName));
    }

    [Fact]
    public void CheckProtectedExecutable_AllowsNormalGameExecutable()
    {
        Assert.False(NativeEngineService.CheckProtectedExecutable(@"C:\Games\eldenring.exe"));
    }
}
