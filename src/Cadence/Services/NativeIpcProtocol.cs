using System.Runtime.InteropServices;
using Cadence.Models;

namespace Cadence.Services;

public enum NativeGraphicsApi : uint
{
    Unknown = 0,
    DirectX11 = 1,
    DirectX12 = 2,
    Vulkan = 3,
    OpenGL = 4
}

public enum NativeOverlayHudMode : uint
{
    Mini = 0,
    Graph = 1,
    Hidden = 2
}

[Flags]
public enum NativeFeatureFlags : uint
{
    None = 0,
    ForceFlipModel = 1u << 0,
    AllowTearing = 1u << 1,
    EnableOverlay = 1u << 2,
    FlagGpuFencePacing = 1u << 3,
    FlagVrrMode = 1u << 4,
    OverlayStartHidden = 1u << 5,
    OverlayGraphMode = 1u << 6,
    FlagFrameGenAware = 1u << 7,
    FlagPlayStationGlyphs = 1u << 8,
    FlagEnableResourceInspector = 1u << 9,
    FlagEnableGpuTimestamps = 1u << 10
}

[Flags]
public enum NativePresentDiagFlags : uint
{
    None = 0,
    HasSample = 1u << 0,
    SwapChainIntercepted = 1u << 1,
    SwapChainAllowTearing = 1u << 2,
    PresentAllowTearing = 1u << 3,
    ExclusiveFullscreen = 1u << 4,
    WaitableSwapChainActive = 1u << 5,
    ScanoutHardwareStats = 1u << 6,
    FlipUpgraded = 1u << 7
}

/// <summary>
/// Host-written Stability Guard payload slice starting at byte offset 140 inside NativeIpcBlock.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 44, Pack = 4)]
public unsafe struct NativeStabilityIpcPayload
{
    public const int CulpritCapacity = 32;

    [FieldOffset(0)] public uint StatusCode;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public uint RecommendedFps;
    [FieldOffset(12)] public fixed byte Culprit[32];

    public static NativeStabilityIpcPayload Create(
        StabilityVerdict verdict,
        StabilityOptimizationFlags flags,
        uint recommendedFps,
        string? culprit)
    {
        NativeStabilityIpcPayload payload = default;
        payload.StatusCode = (uint)verdict;
        payload.Flags = (uint)flags;
        payload.RecommendedFps = recommendedFps;

        if (!string.IsNullOrWhiteSpace(culprit))
        {
            string trimmed = culprit.Trim();
            int written = 0;
            for (int i = 0; i < trimmed.Length && written < CulpritCapacity - 1; i++)
            {
                char ch = trimmed[i];
                if (ch is >= (char)0x20 and <= (char)0x7E)
                {
                    payload.Culprit[written++] = (byte)ch;
                }
                else if (ch > 0x7E)
                {
                    payload.Culprit[written++] = (byte)'_';
                }
            }
            payload.Culprit[written] = 0;
        }

        return payload;
    }
}

/// <summary>
/// Host-written target configuration payload slice starting at byte offset 12 inside NativeIpcBlock.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 20, Pack = 4)]
public struct NativeHostConfigPayload
{
    [FieldOffset(0)] public uint TargetPid;
    [FieldOffset(4)] public uint TargetFpsNum;
    [FieldOffset(8)] public uint TargetFpsDen;
    [FieldOffset(12)] public uint PacingMode;
    [FieldOffset(16)] public uint Flags;
}

/// <summary>
/// Binary-compatible C# mirror of cadence::ipc::IpcBlock in native/Cadence.Hook/include/cadence/ipc_protocol.h.
/// Must remain exactly 256 bytes with matching field offsets.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 256, Pack = 8)]
public unsafe struct NativeIpcBlock
{
    public const uint IpcMagic = 0x434D5031u; // "CMP1"
    public const uint IpcVersion = 1u;
    public const string SharedMemoryName = @"Local\Cadence_IPC_v1";
    public const int ConfigSequenceOffset = 8;
    public const int HostConfigPayloadOffset = 12;
    public const int OverlayCommandSequenceOffset = 72;
    public const int OverlayVisibleOffset = 92;
    public const int StabilityPayloadOffset = 140;
    public const int TargetSyncIntervalOffset = 184;
    public const int OverlayChordPresetOffset = 204;
    public const int OverlayKeyboardHotkeyOffset = 208;
    public const int StabilitySequenceOffset = 212;

    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public uint Version;
    [FieldOffset(8)] public uint ConfigSequence;
    [FieldOffset(12)] public uint TargetPid;
    [FieldOffset(16)] public uint TargetFpsNum;
    [FieldOffset(20)] public uint TargetFpsDen;
    [FieldOffset(24)] public uint PacingMode;
    [FieldOffset(28)] public uint Flags;

    [FieldOffset(32)] public uint HookedPid;
    [FieldOffset(36)] public uint GraphicsApi;
    [FieldOffset(40)] public ulong FrameCount;
    [FieldOffset(48)] public ulong LastFrameTimeUs;
    [FieldOffset(56)] public uint AvgFpsX100;
    [FieldOffset(60)] public uint ActiveFlags;
    [FieldOffset(64)] public ulong HeartbeatMs;

    [FieldOffset(72)] public uint OverlayCommandSequence;
    [FieldOffset(76)] public uint OverlayTargetFpsNum;
    [FieldOffset(80)] public uint OverlayTargetFpsDen;
    [FieldOffset(84)] public uint OverlayPacingMode;
    [FieldOffset(88)] public uint OverlayHudMode;
    [FieldOffset(92)] public uint OverlayVisible;

    [FieldOffset(96)] public ulong LastWorkTimeUs;
    [FieldOffset(104)] public ulong AvgWorkTimeUs;
    [FieldOffset(112)] public ulong P99FrameTimeUs;
    [FieldOffset(120)] public uint OnePercentLowX100;
    [FieldOffset(124)] public uint HitchCount;
    [FieldOffset(128)] public uint BudgetOverrunCount;
    [FieldOffset(132)] public uint HeadroomPercentX10;
    [FieldOffset(136)] public uint FrametimeJitterUs;

    [FieldOffset(140)] public uint StabilityStatusCode;
    [FieldOffset(144)] public uint StabilityFlags;
    [FieldOffset(148)] public uint StabilityRecommendedFps;
    [FieldOffset(152)] public fixed byte StabilityCulprit[32];

    [FieldOffset(184)] public uint TargetSyncInterval;
    [FieldOffset(188)] public uint ScanoutJudderCount;
    [FieldOffset(192)] public uint ScanoutJitterUs;
    [FieldOffset(196)] public uint GpuWaitTimeUs;
    [FieldOffset(200)] public uint ActiveSyncInterval;

    [FieldOffset(204)] public uint OverlayChordPreset;
    [FieldOffset(208)] public uint OverlayKeyboardHotkey;

    [FieldOffset(212)] public uint StabilitySequence;
    [FieldOffset(216)] public uint GpuExecTimeUs;
    [FieldOffset(220)] public uint GpuExecStatus;
    [FieldOffset(224)] public uint PresentDiagFlags;
    [FieldOffset(228)] public uint RawSyncInterval;
    [FieldOffset(232)] public uint AvgScanoutIntervalUs;
    [FieldOffset(236)] public fixed byte Reserved[20];

    public void ApplyHostConfigPayload(uint configSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides)
    {
        Magic = IpcMagic;
        Version = IpcVersion;
        ConfigSequence = configSequence;
        TargetPid = payload.TargetPid;
        TargetFpsNum = payload.TargetFpsNum;
        TargetFpsDen = payload.TargetFpsDen;
        PacingMode = payload.PacingMode;
        Flags = payload.Flags;
        if (resetOverlayOverrides)
        {
            OverlayCommandSequence = 0;
            OverlayVisible = 0;
        }
    }

    public void ApplyStabilityPayload(in NativeStabilityIpcPayload payload)
    {
        StabilityStatusCode = payload.StatusCode;
        StabilityFlags = payload.Flags;
        StabilityRecommendedFps = payload.RecommendedFps;
        for (int i = 0; i < NativeStabilityIpcPayload.CulpritCapacity; i++)
        {
            StabilityCulprit[i] = payload.Culprit[i];
        }
    }

    public string GetStabilityCulpritString()
    {
        int len = 0;
        while (len < NativeStabilityIpcPayload.CulpritCapacity && StabilityCulprit[len] != 0)
        {
            len++;
        }

        if (len == 0)
        {
            return string.Empty;
        }

        fixed (byte* ptr = StabilityCulprit)
        {
            return System.Text.Encoding.ASCII.GetString(ptr, len);
        }
    }
}
