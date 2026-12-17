#include "hook_runtime.h"
#include "consolemode/present_arbiter.h"

#include <windows.h>
#include <MinHook.h>

#include <atomic>
#include <mutex>
#include <unordered_set>

namespace consolemode::hook_runtime {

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

void SyncConfigLocked(const HookConfigSnapshot& cfg) {
    if (cfg.config_sequence == 0 || cfg.config_sequence == g_last_config_seq) {
        return;
    }

    g_last_config_seq = cfg.config_sequence;
    if (cfg.applies_to_this_process) {
        g_pacer.Configure(cfg.target_fps_num, cfg.target_fps_den, cfg.pacing_mode);
        g_current_pacing_mode.store(static_cast<uint32_t>(cfg.pacing_mode), std::memory_order_relaxed);
        g_want_allow_tearing.store((cfg.flags & ipc::FlagAllowTearing) != 0u, std::memory_order_relaxed);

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

        if (overlay_enabled) {
            g_active_flags.fetch_or(ipc::FlagEnableOverlay, std::memory_order_relaxed);
        } else {
            g_active_flags.fetch_and(~ipc::FlagEnableOverlay, std::memory_order_relaxed);
        }
    } else {
        g_pacer.Configure(0, 1, ipc::PacingMode::HybridWait);
        g_current_pacing_mode.store(static_cast<uint32_t>(ipc::PacingMode::HybridWait), std::memory_order_relaxed);
        g_want_allow_tearing.store(false, std::memory_order_relaxed);
        g_overlay_state.SyncFromHostConfig(cfg.config_sequence, 0, 1, ipc::PacingMode::HybridWait, false);
        g_active_flags.fetch_and(~ipc::FlagEnableOverlay, std::memory_order_relaxed);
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

bool ProcessPresentBoundary(
    ipc::GraphicsApi api,
    int depth_before,
    OverlayRenderCallback overlay_cb,
    void* overlay_user_data) {
    if (!g_initialized.load(std::memory_order_acquire)) {
        return false;
    }

    if (!g_arbiter.ShouldProcessPresent(api, GetTickCount64(), depth_before)) {
        return false;
    }

    PacerTelemetry telemetry{};
    uint32_t flags_snapshot = 0;
    {
        std::lock_guard<std::mutex> pacer_lock(g_pacer_mutex);

        HookConfigSnapshot cfg{};
        {
            std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
            cfg = g_ipc.ReadConfig();
        }

        SyncConfigLocked(cfg);
        g_pacer.Pace();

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

                std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
                g_ipc.WriteOverlayOverride(
                    g_overlay_state.OverlayCommandSeq(),
                    g_overlay_state.TargetFpsNum(),
                    g_overlay_state.TargetFpsDen(),
                    g_overlay_state.PacingMode(),
                    g_overlay_state.HudMode(),
                    g_overlay_state.IsMenuOpen());
            }
        }
    }

    if (telemetry.frame_count == 1 || (telemetry.frame_count % 8) == 0) {
        std::lock_guard<std::mutex> ipc_lock(g_ipc_mutex);
        g_ipc.WriteTelemetry(api, telemetry, flags_snapshot);
    }

    return true;
}

} // namespace consolemode::hook_runtime
