#include "hook_runtime.h"
#include "cadence/present_arbiter.h"

#include <windows.h>
#include <MinHook.h>

#include <atomic>
#include <mutex>
#include <unordered_set>

namespace cadence::hook_runtime {

namespace {

thread_local int t_present_depth = 0;

std::mutex g_init_mutex;
std::mutex g_hook_mutex;
std::mutex g_ipc_mutex;
std::mutex g_pacer_mutex;

std::unordered_set<void*> g_hooked_targets;
IpcClient g_ipc;
FramePacer g_pacer;
OverlayState g_overlay_state;
arbiter::PresentArbiter g_arbiter;
uint32_t g_last_config_seq = 0;

std::atomic<bool> g_initialized{false};
std::atomic<uint32_t> g_active_flags{0};
std::atomic<uint32_t> g_current_pacing_mode{static_cast<uint32_t>(ipc::PacingMode::HybridWait)};
std::atomic<bool> g_want_allow_tearing{false};
std::atomic<bool> g_want_gpu_fence_pacing{false};
std::atomic<bool> g_want_vrr_mode{false};
std::atomic<bool> g_want_frame_gen_aware{false};
std::atomic<uint32_t> g_target_sync_interval{0};
std::atomic<uint32_t> g_overlay_chord_preset{0};
std::atomic<uint32_t> g_overlay_keyboard_hotkey{0};
std::atomic<bool> g_use_playstation_glyphs{false};
std::atomic<bool> g_want_resource_inspector{false};
std::atomic<bool> g_want_gpu_timestamps{false};

void SyncConfigLocked(const HookConfigSnapshot& cfg) {
    if (cfg.config_sequence == 0 || cfg.config_sequence == g_last_config_seq) {
        return;
    }

    g_last_config_seq = cfg.config_sequence;
    if (cfg.applies_to_this_process) {
        const bool gpu_fence = (cfg.flags & ipc::FlagGpuFencePacing) != 0u;
        const bool vrr_mode = (cfg.flags & ipc::FlagVrrMode) != 0u;
        const bool fg_aware = (cfg.flags & ipc::FlagFrameGenAware) != 0u;
        const bool ps_glyphs = (cfg.flags & ipc::FlagPlayStationGlyphs) != 0u;
        const bool rri_enabled = (cfg.flags & ipc::FlagEnableResourceInspector) != 0u;
        const bool gpu_ts_enabled = (cfg.flags & ipc::FlagEnableGpuTimestamps) != 0u;

        g_pacer.Configure(cfg.target_fps_num, cfg.target_fps_den, cfg.pacing_mode);
        g_pacer.SetFrameGenAware(fg_aware);
        g_pacer.SetTargetSyncInterval(cfg.target_sync_interval);

        g_current_pacing_mode.store(static_cast<uint32_t>(cfg.pacing_mode), std::memory_order_relaxed);
        g_want_allow_tearing.store((cfg.flags & ipc::FlagAllowTearing) != 0u, std::memory_order_relaxed);
        g_want_gpu_fence_pacing.store(gpu_fence, std::memory_order_relaxed);
        g_want_vrr_mode.store(vrr_mode, std::memory_order_relaxed);
        g_want_frame_gen_aware.store(fg_aware, std::memory_order_relaxed);
        g_target_sync_interval.store(cfg.target_sync_interval, std::memory_order_relaxed);
        g_overlay_chord_preset.store(cfg.overlay_chord_preset, std::memory_order_relaxed);
        g_overlay_keyboard_hotkey.store(cfg.overlay_keyboard_hotkey, std::memory_order_relaxed);
        g_use_playstation_glyphs.store(ps_glyphs, std::memory_order_relaxed);
        g_want_resource_inspector.store(rri_enabled, std::memory_order_relaxed);
        g_want_gpu_timestamps.store(gpu_ts_enabled, std::memory_order_relaxed);

        const bool overlay_enabled = (cfg.flags & ipc::FlagEnableOverlay) != 0u;

        ipc::OverlayHudMode initial_hud = ipc::OverlayHudMode::Mini;
        if ((cfg.flags & ipc::FlagOverlayStartHidden) != 0u) {
            initial_hud = ipc::OverlayHudMode::Hidden;
        } else if ((cfg.flags & ipc::FlagOverlayGraphMode) != 0u) {
            initial_hud = ipc::OverlayHudMode::Graph;
        }

        g_overlay_state.SyncFromHostConfig(
            cfg.config_sequence,
            cfg.target_fps_num,
            cfg.target_fps_den,
            cfg.pacing_mode,
            overlay_enabled,
            initial_hud);

        uint32_t flag_mask =
            ipc::FlagEnableOverlay |
            ipc::FlagGpuFencePacing |
            ipc::FlagVrrMode |
            ipc::FlagFrameGenAware |
            ipc::FlagPlayStationGlyphs |
            ipc::FlagEnableResourceInspector |
            ipc::FlagEnableGpuTimestamps;
        uint32_t set_bits = 0;
        if (overlay_enabled) set_bits |= ipc::FlagEnableOverlay;
        if (gpu_fence) set_bits |= ipc::FlagGpuFencePacing;
        if (vrr_mode) set_bits |= ipc::FlagVrrMode;
        if (fg_aware) set_bits |= ipc::FlagFrameGenAware;
        if (ps_glyphs) set_bits |= ipc::FlagPlayStationGlyphs;
        if (rri_enabled) set_bits |= ipc::FlagEnableResourceInspector;
        if (gpu_ts_enabled) set_bits |= ipc::FlagEnableGpuTimestamps;

        g_active_flags.fetch_and(~flag_mask, std::memory_order_relaxed);
        if (set_bits != 0u) {
            g_active_flags.fetch_or(set_bits, std::memory_order_relaxed);
        }
    } else {
        g_pacer.Configure(0, 1, ipc::PacingMode::HybridWait);
        g_pacer.SetFrameGenAware(false);
        g_pacer.SetTargetSyncInterval(0u);
        g_current_pacing_mode.store(static_cast<uint32_t>(ipc::PacingMode::HybridWait), std::memory_order_relaxed);
        g_want_allow_tearing.store(false, std::memory_order_relaxed);
        g_want_gpu_fence_pacing.store(false, std::memory_order_relaxed);
        g_want_vrr_mode.store(false, std::memory_order_relaxed);
        g_want_frame_gen_aware.store(false, std::memory_order_relaxed);
        g_target_sync_interval.store(0u, std::memory_order_relaxed);
        g_overlay_chord_preset.store(0u, std::memory_order_relaxed);
        g_overlay_keyboard_hotkey.store(0u, std::memory_order_relaxed);
        g_use_playstation_glyphs.store(false, std::memory_order_relaxed);
        g_want_resource_inspector.store(false, std::memory_order_relaxed);
        g_want_gpu_timestamps.store(false, std::memory_order_relaxed);
        g_overlay_state.SyncFromHostConfig(cfg.config_sequence, 0, 1, ipc::PacingMode::HybridWait, false);
        g_active_flags.fetch_and(
            ~(ipc::FlagEnableOverlay | ipc::FlagGpuFencePacing | ipc::FlagVrrMode | ipc::FlagFrameGenAware | ipc::FlagPlayStationGlyphs | ipc::FlagEnableResourceInspector | ipc::FlagEnableGpuTimestamps),
            std::memory_order_relaxed);
    }
}

} // namespace

ScopedPresentScope::ScopedPresentScope()
    : depth_before_(t_present_depth++) {
}

ScopedPresentScope::~ScopedPresentScope() {
    --t_present_depth;
}

bool Initialize() {
    std::lock_guard<std::mutex> init_lock(g_init_mutex);
    if (g_initialized.load(std::memory_order_acquire)) {
        return true;
    }

    {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.Connect();
    }

    if (MH_Initialize() != MH_OK) {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.Disconnect();
        return false;
    }

    {
        std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
        g_pacer.Reset();
        g_overlay_state = OverlayState{};
        g_last_config_seq = 0;
    }

    g_arbiter.Reset();
    g_active_flags.store(0, std::memory_order_relaxed);
    g_current_pacing_mode.store(static_cast<uint32_t>(ipc::PacingMode::HybridWait), std::memory_order_relaxed);
    g_want_allow_tearing.store(false, std::memory_order_relaxed);
    g_want_gpu_fence_pacing.store(false, std::memory_order_relaxed);
    g_want_vrr_mode.store(false, std::memory_order_relaxed);
    g_want_frame_gen_aware.store(false, std::memory_order_relaxed);
    g_target_sync_interval.store(0u, std::memory_order_relaxed);

    g_initialized.store(true, std::memory_order_release);
    return true;
}

void DisableAllHooks() {
    if (!g_initialized.load(std::memory_order_acquire)) {
        return;
    }

    std::lock_guard<std::mutex> hook_lock(g_hook_mutex);
    MH_DisableHook(MH_ALL_HOOKS);
}

void Shutdown() {
    std::lock_guard<std::mutex> init_lock(g_init_mutex);
    if (!g_initialized.exchange(false, std::memory_order_acq_rel)) {
        return;
    }

    {
        std::lock_guard<std::mutex> hook_lock(g_hook_mutex);
        MH_DisableHook(MH_ALL_HOOKS);
        MH_Uninitialize();
        g_hooked_targets.clear();
    }

    {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.Disconnect();
    }

    g_arbiter.Reset();
}

bool CreateAndEnableHook(void* target, void* detour, void** original) {
    if (target == nullptr || detour == nullptr || !g_initialized.load(std::memory_order_acquire)) {
        return false;
    }

    std::lock_guard<std::mutex> hook_lock(g_hook_mutex);
    if (!g_initialized.load(std::memory_order_acquire)) {
        return false;
    }

    if (g_hooked_targets.find(target) != g_hooked_targets.end()) {
        return false;
    }

    if (MH_CreateHook(target, detour, original) != MH_OK) {
        return false;
    }

    if (MH_EnableHook(target) != MH_OK) {
        MH_RemoveHook(target);
        return false;
    }

    g_hooked_targets.insert(target);
    return true;
}

HookConfigSnapshot ReadConfigSnapshot() {
    std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
    return g_ipc.ReadConfig();
}

void ResetPacer() {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.Reset();
}

void AddActiveFlags(uint32_t mask) {
    if (mask != 0u) {
        g_active_flags.fetch_or(mask, std::memory_order_relaxed);
    }
}

void ClearActiveFlags(uint32_t mask) {
    if (mask != 0u) {
        g_active_flags.fetch_and(~mask, std::memory_order_relaxed);
    }
}

uint32_t ActiveFlags() {
    return g_active_flags.load(std::memory_order_relaxed);
}

ipc::PacingMode CurrentPacingMode() {
    return static_cast<ipc::PacingMode>(g_current_pacing_mode.load(std::memory_order_relaxed));
}

bool WantAllowTearing() {
    return g_want_allow_tearing.load(std::memory_order_relaxed);
}

bool WantGpuFencePacing() {
    return g_want_gpu_fence_pacing.load(std::memory_order_relaxed);
}

bool WantVrrMode() {
    return g_want_vrr_mode.load(std::memory_order_relaxed);
}

bool WantFrameGenAware() {
    return g_want_frame_gen_aware.load(std::memory_order_relaxed);
}

uint32_t TargetSyncInterval() {
    return g_target_sync_interval.load(std::memory_order_relaxed);
}

uint32_t OverlayChordPreset() {
    return g_overlay_chord_preset.load(std::memory_order_relaxed);
}

uint32_t OverlayKeyboardHotkey() {
    return g_overlay_keyboard_hotkey.load(std::memory_order_relaxed);
}

bool UsePlayStationGlyphs() {
    return g_use_playstation_glyphs.load(std::memory_order_relaxed);
}

bool IsResourceInspectorEnabled() {
    return g_want_resource_inspector.load(std::memory_order_relaxed);
}

bool WantGpuTimestamps() {
    return g_want_gpu_timestamps.load(std::memory_order_relaxed);
}

static int64_t QueryNowNs() {
    static const int64_t freq = []() {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f.QuadPart > 0 ? f.QuadPart : 1'000'000LL;
    }();
    LARGE_INTEGER counter{};
    QueryPerformanceCounter(&counter);
    const int64_t seconds = counter.QuadPart / freq;
    const int64_t remainder = counter.QuadPart % freq;
    return seconds * 1'000'000'000LL + (remainder * 1'000'000'000LL) / freq;
}

bool ShouldSkipPresentForFrameGen() {
    if (!g_want_frame_gen_aware.load(std::memory_order_relaxed)) {
        return false;
    }
    const int64_t now_ns = QueryNowNs();
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    return g_pacer.ShouldSkipForFrameGen(now_ns);
}

bool UsePipelinedGpuSync() {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    return g_pacer.UsePipelinedGpuSync();
}

void RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats) {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.RecordScanoutSample(scanout_qpc_ns, present_refresh_count, is_hardware_stats);
}

void RecordGpuExecutionSample(uint32_t gpu_exec_us, ipc::GpuExecStatusCode status) {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.SetGpuExecutionSample(gpu_exec_us, status);
}

void SetActiveSyncInterval(uint32_t interval) {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.SetActiveSyncInterval(interval);
}

void SetPresentDiagnostics(uint32_t diag_flags, uint32_t raw_sync_interval) {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.SetPresentDiagnostics(diag_flags, raw_sync_interval);
}

void MarkFrameWorkStart() {
    std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);
    g_pacer.MarkFrameWorkStart();
}

bool CanProcessPresent(ipc::GraphicsApi api, int depth_before) {
    if (!g_initialized.load(std::memory_order_acquire)) {
        return false;
    }

    return g_arbiter.CanProcessPresent(api, GetTickCount64(), depth_before);
}

bool ProcessPresentBoundary(
    ipc::GraphicsApi api,
    int depth_before,
    OverlayRenderCallback overlay_cb,
    void* overlay_user_data,
    uint64_t gpu_wait_us,
    bool is_fg_interpolated) {
    if (!g_initialized.load(std::memory_order_acquire)) {
        return false;
    }

    if (!g_arbiter.ShouldProcessPresent(api, GetTickCount64(), depth_before)) {
        return false;
    }

    HookConfigSnapshot cfg{};
    {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        cfg = g_ipc.ReadConfig();
    }

    struct OverlayOverridePending {
        bool pending = false;
        uint32_t seq = 0;
        uint32_t fps_num = 0;
        uint32_t fps_den = 1;
        ipc::PacingMode pacing_mode = ipc::PacingMode::HybridWait;
        ipc::OverlayHudMode hud_mode = ipc::OverlayHudMode::Mini;
        bool menu_open = false;
    } override_pending;

    PacerTelemetry telemetry{};
    uint32_t flags_snapshot = 0;
    {
        std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);

        SyncConfigLocked(cfg);
        g_pacer.Pace(gpu_wait_us, is_fg_interpolated);

        telemetry = g_pacer.Telemetry();
        if (telemetry.last_frametime_us > 0) {
            g_overlay_state.PushFrameTimeMs(static_cast<float>(telemetry.last_frametime_us) / 1000.0f);
        }

        if (telemetry.frame_count == 1 || (telemetry.frame_count % 16) == 0) {
            std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
            g_overlay_state.UpdateStabilitySnapshot(g_ipc.ReadStabilitySnapshot());
        }

        flags_snapshot = g_active_flags.load(std::memory_order_relaxed);

        if (overlay_cb != nullptr && g_overlay_state.IsOverlayEnabled()) {
            bool config_changed = false;
            overlay_cb(telemetry, flags_snapshot, g_overlay_state, config_changed, overlay_user_data);

            if (config_changed) {
                g_pacer.Configure(
                    g_overlay_state.TargetFpsNum(),
                    g_overlay_state.TargetFpsDen(),
                    g_overlay_state.PacingMode());
                g_current_pacing_mode.store(
                    static_cast<uint32_t>(g_overlay_state.PacingMode()),
                    std::memory_order_relaxed);

                override_pending.pending = true;
                override_pending.seq = g_overlay_state.OverlayCommandSeq();
                override_pending.fps_num = g_overlay_state.TargetFpsNum();
                override_pending.fps_den = g_overlay_state.TargetFpsDen();
                override_pending.pacing_mode = g_overlay_state.PacingMode();
                override_pending.hud_mode = g_overlay_state.HudMode();
                override_pending.menu_open = g_overlay_state.IsMenuOpen();
            }
        }
    }

    if (override_pending.pending) {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.WriteOverlayOverride(
            override_pending.seq,
            override_pending.fps_num,
            override_pending.fps_den,
            override_pending.pacing_mode,
            override_pending.hud_mode,
            override_pending.menu_open);
    }

    if (telemetry.frame_count == 1 || (telemetry.frame_count % 8) == 0) {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.WriteTelemetry(api, telemetry, flags_snapshot);
    }

    return true;
}

} // namespace cadence::hook_runtime
