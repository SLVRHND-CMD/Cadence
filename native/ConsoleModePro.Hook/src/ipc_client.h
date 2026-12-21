#pragma once

#include "consolemode/frame_pacer.h"
#include "consolemode/ipc_protocol.h"
#include "consolemode/overlay_state.h"

#include <windows.h>

namespace consolemode {

struct HookConfigSnapshot {
    uint32_t config_sequence = 0;
    uint32_t target_fps_num = 0;
    uint32_t target_fps_den = 1;
    ipc::PacingMode pacing_mode = ipc::PacingMode::HybridWait;
    uint32_t flags = ipc::FlagNone;
    uint32_t target_sync_interval = 0;
    uint32_t overlay_chord_preset = 0;
    uint32_t overlay_keyboard_hotkey = 0;
    bool applies_to_this_process = false;
};

class IpcClient {
public:
    IpcClient() = default;
    ~IpcClient();

    IpcClient(const IpcClient&) = delete;
    IpcClient& operator=(const IpcClient&) = delete;

    bool Connect();
    void Disconnect();
    bool IsConnected() const { return block_ != nullptr; }

    HookConfigSnapshot ReadConfig();
    StabilityOverlaySnapshot ReadStabilitySnapshot();
    void WriteTelemetry(
        ipc::GraphicsApi api,
        const PacerTelemetry& telemetry,
        uint32_t active_flags);
    void WriteOverlayOverride(
        uint32_t seq,
        uint32_t fps_num,
        uint32_t fps_den,
        ipc::PacingMode mode,
        ipc::OverlayHudMode hud_mode,
        bool visible);

private:
    HANDLE mapping_handle_ = nullptr;
    volatile ipc::IpcBlock* block_ = nullptr;
    uint32_t current_pid_ = 0;
};

} // namespace consolemode
