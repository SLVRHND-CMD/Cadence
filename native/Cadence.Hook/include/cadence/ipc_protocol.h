#pragma once

#include <cstddef>
#include <cstdint>

namespace cadence::ipc {

inline constexpr uint32_t kIpcMagic = 0x434D5031u; // "CMP1"
inline constexpr uint32_t kIpcVersion = 1u;
inline constexpr const wchar_t* kSharedMemoryName = L"Local\\Cadence_IPC_v1";

enum class PacingMode : uint32_t {
    HybridWait = 0,
    WaitableSwapChain = 1,
    BusyWait = 2,
};

enum class OverlayHudMode : uint32_t {
    Mini = 0,
    Graph = 1,
    Hidden = 2,
};

enum class GraphicsApi : uint32_t {
    Unknown = 0,
    DirectX11 = 1,
    DirectX12 = 2,
    Vulkan = 3,
    OpenGL = 4,
};

enum class StabilityVerdictCode : uint32_t {
    Unknown = 0,
    Stable = 1,
    GpuBound = 2,
    CpuBound = 3,
    BackgroundInterference = 4,
    MemoryOrPagingHitch = 5,
    PacingJitter = 6,
    ScanoutCadenceDrift = 7,
};

enum StabilityStatusFlags : uint32_t {
    StabilityFlagNone = 0,
    StabilityFlagCpuAffinityOptimized = 1u << 0,
    StabilityFlagProcessPriorityBoosted = 1u << 1,
    StabilityFlagEcoQosDisabled = 1u << 2,
    StabilityFlagAutoTierSteppedDown = 1u << 3,
};

enum class OverlayChordPreset : uint32_t {
    Default = 0,
    BumperBack = 1,
    BumperStart = 2,
    TriggerBack = 3,
    GuideConfirm = 4,
};

enum class OverlayKeyboardHotkey : uint32_t {
    AltC = 0,
    AltEnd = 1,
    AltF8 = 2,
};

enum FeatureFlags : uint32_t {
    FlagNone = 0,
    FlagForceFlipModel = 1u << 0,
    FlagAllowTearing = 1u << 1,
    FlagEnableOverlay = 1u << 2,
    FlagGpuFencePacing = 1u << 3,
    FlagVrrMode = 1u << 4,
    FlagOverlayStartHidden = 1u << 5,
    FlagOverlayGraphMode = 1u << 6,
    FlagFrameGenAware = 1u << 7,
    FlagPlayStationGlyphs = 1u << 8,
    FlagEnableResourceInspector = 1u << 9,
    FlagEnableGpuTimestamps = 1u << 10,
};

enum class GpuExecStatusCode : uint32_t {
    NotInstrumented = 0,
    Available = 1,
    Unsupported = 2,
    Unavailable = 3,
    InvalidSample = 4,
    Disjoint = 5,
    DeviceRemoved = 6,
};

enum PresentDiagFlags : uint32_t {
    PresentDiagNone = 0,
    PresentDiagHasSample = 1u << 0,
    PresentDiagSwapChainIntercepted = 1u << 1,
    PresentDiagSwapChainAllowTearing = 1u << 2,
    PresentDiagPresentAllowTearing = 1u << 3,
    PresentDiagExclusiveFullscreen = 1u << 4,
    PresentDiagWaitableSwapChainActive = 1u << 5,
    PresentDiagScanoutHardwareStats = 1u << 6,
    PresentDiagFlipUpgraded = 1u << 7,
};

inline constexpr uint32_t kKnownPresentDiagFlagsMask =
    PresentDiagHasSample |
    PresentDiagSwapChainIntercepted |
    PresentDiagSwapChainAllowTearing |
    PresentDiagPresentAllowTearing |
    PresentDiagExclusiveFullscreen |
    PresentDiagWaitableSwapChainActive |
    PresentDiagScanoutHardwareStats |
    PresentDiagFlipUpgraded;

inline constexpr uint32_t kKnownFeatureFlagsMask =
    FlagForceFlipModel |
    FlagAllowTearing |
    FlagEnableOverlay |
    FlagGpuFencePacing |
    FlagVrrMode |
    FlagOverlayStartHidden |
    FlagOverlayGraphMode |
    FlagFrameGenAware |
    FlagPlayStationGlyphs |
    FlagEnableResourceInspector |
    FlagEnableGpuTimestamps;

#pragma pack(push, 8)
struct IpcBlock {
    // Host-written configuration (bytes 0..31)
    uint32_t magic;
    uint32_t version;
    uint32_t config_sequence;
    uint32_t target_pid;
    uint32_t target_fps_num;
    uint32_t target_fps_den;
    uint32_t pacing_mode;
    uint32_t flags;

    // Hook-written live telemetry (bytes 32..71)
    uint32_t hooked_pid;
    uint32_t graphics_api;
    uint64_t frame_count;
    uint64_t last_frametime_us;
    uint32_t avg_fps_x100;
    uint32_t active_flags;
    uint64_t heartbeat_ms;

    // Overlay -> Host live override commands (bytes 72..95)
    uint32_t overlay_command_sequence;
    uint32_t overlay_target_fps_num;
    uint32_t overlay_target_fps_den;
    uint32_t overlay_pacing_mode;
    uint32_t overlay_hud_mode;
    uint32_t overlay_visible;

    // Hook-written Stability Guard telemetry (bytes 96..139)
    uint64_t last_work_time_us;
    uint64_t avg_work_time_us;
    uint64_t p99_frametime_us;
    uint32_t one_percent_low_x100;
    uint32_t hitch_count;
    uint32_t budget_overrun_count;
    uint32_t headroom_percent_x10;
    uint32_t frametime_jitter_us;

    // Host-written Stability Guard diagnosis for overlay (bytes 140..183)
    uint32_t stability_status_code;
    uint32_t stability_flags;
    uint32_t stability_recommended_fps;
    char stability_culprit[32];

    // VRR & scanout telemetry extensions (bytes 184..203)
    uint32_t target_sync_interval;   // Host-written inside config_sequence seqlock
    uint32_t scanout_judder_count;   // Hook-written
    uint32_t scanout_jitter_us;      // Hook-written
    uint32_t gpu_wait_time_us;       // Hook-written
    uint32_t active_sync_interval;   // Hook-written

    // Couch PC overlay configuration (bytes 204..211)
    uint32_t overlay_chord_preset;     // Host-written inside config_sequence seqlock
    uint32_t overlay_keyboard_hotkey;  // Host-written inside config_sequence seqlock

    // Host-written odd/even seqlock for bytes 140..183 (bytes 212..215)
    uint32_t stability_sequence;

    // Hook-written per-frame GPU execution timestamp telemetry (bytes 216..223)
    uint32_t gpu_exec_time_us;         // Valid only when gpu_exec_status == Available
    uint32_t gpu_exec_status;          // GpuExecStatusCode

    // Hook-written per-frame presentation & VRR path diagnostics (bytes 224..235)
    uint32_t present_diag_flags;       // PresentDiagFlags bitmask
    uint32_t raw_sync_interval;        // SyncInterval passed by the game before Cadence policy
    uint32_t avg_scanout_interval_us;  // Rolling mean scanout interval in microseconds

    // Reserved for future milestones (bytes 236..255)
    uint8_t reserved[20];
};
#pragma pack(pop)

static_assert(sizeof(IpcBlock) == 256, "IpcBlock must be exactly 256 bytes");
static_assert(offsetof(IpcBlock, magic) == 0);
static_assert(offsetof(IpcBlock, config_sequence) == 8);
static_assert(offsetof(IpcBlock, target_fps_num) == 16);
static_assert(offsetof(IpcBlock, hooked_pid) == 32);
static_assert(offsetof(IpcBlock, frame_count) == 40);
static_assert(offsetof(IpcBlock, last_frametime_us) == 48);
static_assert(offsetof(IpcBlock, avg_fps_x100) == 56);
static_assert(offsetof(IpcBlock, heartbeat_ms) == 64);
static_assert(offsetof(IpcBlock, overlay_command_sequence) == 72);
static_assert(offsetof(IpcBlock, overlay_target_fps_num) == 76);
static_assert(offsetof(IpcBlock, overlay_target_fps_den) == 80);
static_assert(offsetof(IpcBlock, overlay_pacing_mode) == 84);
static_assert(offsetof(IpcBlock, overlay_hud_mode) == 88);
static_assert(offsetof(IpcBlock, overlay_visible) == 92);
static_assert(offsetof(IpcBlock, last_work_time_us) == 96);
static_assert(offsetof(IpcBlock, avg_work_time_us) == 104);
static_assert(offsetof(IpcBlock, p99_frametime_us) == 112);
static_assert(offsetof(IpcBlock, one_percent_low_x100) == 120);
static_assert(offsetof(IpcBlock, hitch_count) == 124);
static_assert(offsetof(IpcBlock, budget_overrun_count) == 128);
static_assert(offsetof(IpcBlock, headroom_percent_x10) == 132);
static_assert(offsetof(IpcBlock, frametime_jitter_us) == 136);
static_assert(offsetof(IpcBlock, stability_status_code) == 140);
static_assert(offsetof(IpcBlock, stability_flags) == 144);
static_assert(offsetof(IpcBlock, stability_recommended_fps) == 148);
static_assert(offsetof(IpcBlock, stability_culprit) == 152);
static_assert(offsetof(IpcBlock, target_sync_interval) == 184);
static_assert(offsetof(IpcBlock, scanout_judder_count) == 188);
static_assert(offsetof(IpcBlock, scanout_jitter_us) == 192);
static_assert(offsetof(IpcBlock, gpu_wait_time_us) == 196);
static_assert(offsetof(IpcBlock, active_sync_interval) == 200);
static_assert(offsetof(IpcBlock, overlay_chord_preset) == 204);
static_assert(offsetof(IpcBlock, overlay_keyboard_hotkey) == 208);
static_assert(offsetof(IpcBlock, stability_sequence) == 212);
static_assert(offsetof(IpcBlock, gpu_exec_time_us) == 216);
static_assert(offsetof(IpcBlock, gpu_exec_status) == 220);
static_assert(offsetof(IpcBlock, present_diag_flags) == 224);
static_assert(offsetof(IpcBlock, raw_sync_interval) == 228);
static_assert(offsetof(IpcBlock, avg_scanout_interval_us) == 232);
static_assert(offsetof(IpcBlock, reserved) == 236);

} // namespace cadence::ipc
