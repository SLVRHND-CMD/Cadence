#pragma once

#include "cadence/ipc_client.h"
#include "cadence/frame_pacer.h"
#include "cadence/ipc_protocol.h"
#include "cadence/overlay_state.h"

#include <cstdint>

namespace cadence::hook_runtime {

using OverlayRenderCallback = void (*)(
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed,
    void* user_data);

struct ScopedPresentScope {
    ScopedPresentScope();
    ~ScopedPresentScope();

    ScopedPresentScope(const ScopedPresentScope&) = delete;
    ScopedPresentScope& operator=(const ScopedPresentScope&) = delete;

    int DepthBefore() const { return depth_before_; }

private:
    int depth_before_;
};

bool Initialize();
void DisableAllHooks();
void Shutdown();

bool CreateAndEnableHook(void* target, void* detour, void** original);

HookConfigSnapshot ReadConfigSnapshot();
void ResetPacer();

void AddActiveFlags(uint32_t mask);
void ClearActiveFlags(uint32_t mask);
uint32_t ActiveFlags();

ipc::PacingMode CurrentPacingMode();
bool WantAllowTearing();
bool WantGpuFencePacing();
bool WantVrrMode();
bool WantFrameGenAware();
uint32_t TargetSyncInterval();
uint32_t OverlayChordPreset();
uint32_t OverlayKeyboardHotkey();
bool UsePlayStationGlyphs();
bool IsResourceInspectorEnabled();
bool WantGpuTimestamps();

bool ShouldSkipPresentForFrameGen();
bool UsePipelinedGpuSync();
void RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats);
void RecordGpuExecutionSample(uint32_t gpu_exec_us, ipc::GpuExecStatusCode status);
void SetActiveSyncInterval(uint32_t interval);
void SetPresentDiagnostics(uint32_t diag_flags, uint32_t raw_sync_interval);
void MarkFrameWorkStart();

bool CanProcessPresent(ipc::GraphicsApi api, int depth_before);

bool ProcessPresentBoundary(
    ipc::GraphicsApi api,
    int depth_before,
    OverlayRenderCallback overlay_cb,
    void* overlay_user_data,
    uint64_t gpu_wait_us = 0,
    bool is_fg_interpolated = false);

} // namespace cadence::hook_runtime
