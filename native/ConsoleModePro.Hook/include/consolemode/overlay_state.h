#pragma once

#include "consolemode/ipc_protocol.h"

#include <array>
#include <cstddef>
#include <cstdint>

namespace consolemode {

struct StabilityOverlaySnapshot {
    ipc::StabilityVerdictCode verdict = ipc::StabilityVerdictCode::Unknown;
    uint32_t stability_flags = 0;
    uint32_t recommended_fps = 0;
    char culprit[32]{};
};

class OverlayState {
public:
    static constexpr size_t kHistoryCapacity = 240;

    void PushFrameTimeMs(float ms);
    size_t CopyHistoryOrdered(float* out, size_t max_count) const;

    float AvgMs() const;
    float MaxMs() const;
    float P99Ms() const;

    bool UpdateToggleInputs(bool hotkey_down, bool controller_chord_down);
    bool UpdateHudToggleInput(bool hud_toggle_down);
    void SetMenuOpen(bool open) { menu_open_ = open; }

    void SyncFromHostConfig(
        uint32_t host_seq,
        uint32_t fps_num,
        uint32_t fps_den,
        ipc::PacingMode mode,
        bool overlay_enabled,
        ipc::OverlayHudMode initial_hud_mode = ipc::OverlayHudMode::Mini);

    void UpdateStabilitySnapshot(const StabilityOverlaySnapshot& snap);
    const StabilityOverlaySnapshot& Stability() const { return stability_; }
    static const char* VerdictLabel(ipc::StabilityVerdictCode code);

    void ApplyPresetFps(uint32_t fps_num, uint32_t fps_den);
    void AdjustCustomFps(int delta);
    void SetPacingMode(ipc::PacingMode mode);
    void SetHudMode(ipc::OverlayHudMode hud_mode);
    void CycleHudMode();

    bool IsOverlayEnabled() const { return overlay_enabled_; }
    bool IsMenuOpen() const { return menu_open_; }
    ipc::OverlayHudMode HudMode() const { return hud_mode_; }
    uint32_t TargetFpsNum() const { return target_fps_num_; }
    uint32_t TargetFpsDen() const { return target_fps_den_; }
    int CustomFps() const { return custom_fps_; }
    ipc::PacingMode PacingMode() const { return pacing_mode_; }
    uint32_t OverlayCommandSeq() const { return overlay_command_seq_; }

private:
    std::array<float, kHistoryCapacity> history_{};
    size_t history_write_idx_ = 0;
    size_t history_count_ = 0;

    bool prev_hotkey_down_ = false;
    bool prev_chord_down_ = false;
    bool prev_hud_toggle_down_ = false;
    bool menu_open_ = false;
    bool overlay_enabled_ = false;
    bool has_synced_host_hud_ = false;
    ipc::OverlayHudMode last_host_hud_mode_ = ipc::OverlayHudMode::Mini;
    ipc::OverlayHudMode last_visible_hud_mode_ = ipc::OverlayHudMode::Mini;

    uint32_t last_host_seq_ = 0;
    uint32_t target_fps_num_ = 0;
    uint32_t target_fps_den_ = 1;
    int custom_fps_ = 45;
    ipc::PacingMode pacing_mode_ = ipc::PacingMode::HybridWait;
    ipc::OverlayHudMode hud_mode_ = ipc::OverlayHudMode::Mini;
    uint32_t overlay_command_seq_ = 0;
    StabilityOverlaySnapshot stability_{};
};

bool MatchOverlayChord(uint32_t preset, uint16_t buttons, uint8_t left_trigger, uint8_t right_trigger);
const char* OverlayChordLabel(uint32_t preset, bool playstation_glyphs);

} // namespace consolemode
