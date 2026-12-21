#include "consolemode/overlay_state.h"

#include <algorithm>
#include <cmath>

namespace consolemode {

void OverlayState::PushFrameTimeMs(float ms) {
    const float sanitized = (ms > 0.0f && std::isfinite(ms)) ? ms : 0.0f;
    history_[history_write_idx_] = sanitized;
    history_write_idx_ = (history_write_idx_ + 1) % kHistoryCapacity;
    if (history_count_ < kHistoryCapacity) {
        ++history_count_;
    }
}

size_t OverlayState::CopyHistoryOrdered(float* out, size_t max_count) const {
    if (out == nullptr || max_count == 0 || history_count_ == 0) {
        return 0;
    }

    const size_t to_copy = std::min(history_count_, max_count);
    const size_t oldest_idx = (history_count_ == kHistoryCapacity) ? history_write_idx_ : 0;
    const size_t skip = history_count_ - to_copy;

    for (size_t i = 0; i < to_copy; ++i) {
        const size_t idx = (oldest_idx + skip + i) % kHistoryCapacity;
        out[i] = history_[idx];
    }

    return to_copy;
}

float OverlayState::AvgMs() const {
    if (history_count_ == 0) {
        return 0.0f;
    }

    double sum = 0.0;
    for (size_t i = 0; i < history_count_; ++i) {
        sum += history_[i];
    }
    return static_cast<float>(sum / static_cast<double>(history_count_));
}

float OverlayState::MaxMs() const {
    if (history_count_ == 0) {
        return 0.0f;
    }

    float max_val = 0.0f;
    for (size_t i = 0; i < history_count_; ++i) {
        if (history_[i] > max_val) {
            max_val = history_[i];
        }
    }
    return max_val;
}

float OverlayState::P99Ms() const {
    if (history_count_ == 0) {
        return 0.0f;
    }

    std::array<float, kHistoryCapacity> sorted{};
    const size_t count = CopyHistoryOrdered(sorted.data(), kHistoryCapacity);
    std::sort(sorted.begin(), sorted.begin() + static_cast<std::ptrdiff_t>(count));

    const size_t raw_idx = static_cast<size_t>(std::ceil(0.99 * static_cast<double>(count)));
    const size_t idx = raw_idx == 0 ? 0 : std::min(raw_idx - 1, count - 1);
    return sorted[idx];
}

bool OverlayState::UpdateToggleInputs(bool hotkey_down, bool controller_chord_down) {
    const bool hotkey_rising = hotkey_down && !prev_hotkey_down_;
    const bool chord_rising = controller_chord_down && !prev_chord_down_;
    prev_hotkey_down_ = hotkey_down;
    prev_chord_down_ = controller_chord_down;

    if (hotkey_rising || chord_rising) {
        menu_open_ = !menu_open_;
        return true;
    }

    return false;
}

bool OverlayState::UpdateHudToggleInput(bool hud_toggle_down) {
    const bool toggle_rising = hud_toggle_down && !prev_hud_toggle_down_;
    prev_hud_toggle_down_ = hud_toggle_down;

    if (!toggle_rising) {
        return false;
    }

    if (menu_open_ || hud_mode_ != ipc::OverlayHudMode::Hidden) {
        if (hud_mode_ != ipc::OverlayHudMode::Hidden) {
            last_visible_hud_mode_ = hud_mode_;
        }
        menu_open_ = false;
        hud_mode_ = ipc::OverlayHudMode::Hidden;
    } else {
        hud_mode_ = (last_visible_hud_mode_ == ipc::OverlayHudMode::Hidden)
            ? ipc::OverlayHudMode::Mini
            : last_visible_hud_mode_;
    }

    return true;
}

void OverlayState::SyncFromHostConfig(
    uint32_t host_seq,
    uint32_t fps_num,
    uint32_t fps_den,
    ipc::PacingMode mode,
    bool overlay_enabled,
    ipc::OverlayHudMode initial_hud_mode) {
    if (host_seq == last_host_seq_) {
        return;
    }

    const bool reenabled = !overlay_enabled_ && overlay_enabled;
    last_host_seq_ = host_seq;
    target_fps_num_ = fps_num;
    target_fps_den_ = (fps_den == 0u) ? 1u : fps_den;
    pacing_mode_ = mode;
    overlay_enabled_ = overlay_enabled;

    if (fps_num > 0u) {
        const double effective = static_cast<double>(fps_num) / static_cast<double>(target_fps_den_);
        const int rounded = static_cast<int>(std::lround(effective));
        custom_fps_ = std::clamp(rounded, 15, 360);
    }

    if (!overlay_enabled_) {
        menu_open_ = false;
        return;
    }

    if (!has_synced_host_hud_ || reenabled || initial_hud_mode != last_host_hud_mode_) {
        hud_mode_ = initial_hud_mode;
        if (hud_mode_ != ipc::OverlayHudMode::Hidden) {
            last_visible_hud_mode_ = hud_mode_;
        }
    }

    has_synced_host_hud_ = true;
    last_host_hud_mode_ = initial_hud_mode;
}

void OverlayState::ApplyPresetFps(uint32_t fps_num, uint32_t fps_den) {
    target_fps_num_ = fps_num;
    target_fps_den_ = (fps_den == 0u) ? 1u : fps_den;
    if (fps_num > 0u) {
        const double effective = static_cast<double>(fps_num) / static_cast<double>(target_fps_den_);
        custom_fps_ = std::clamp(static_cast<int>(std::lround(effective)), 15, 360);
    }
    ++overlay_command_seq_;
}

void OverlayState::AdjustCustomFps(int delta) {
    custom_fps_ = std::clamp(custom_fps_ + delta, 15, 360);
    target_fps_num_ = static_cast<uint32_t>(custom_fps_);
    target_fps_den_ = 1u;
    ++overlay_command_seq_;
}

void OverlayState::SetPacingMode(ipc::PacingMode mode) {
    if (pacing_mode_ != mode) {
        pacing_mode_ = mode;
        ++overlay_command_seq_;
    }
}

void OverlayState::SetHudMode(ipc::OverlayHudMode hud_mode) {
    hud_mode_ = hud_mode;
    if (hud_mode != ipc::OverlayHudMode::Hidden) {
        last_visible_hud_mode_ = hud_mode;
    }
}

void OverlayState::UpdateStabilitySnapshot(const StabilityOverlaySnapshot& snap) {
    stability_ = snap;
    stability_.culprit[sizeof(stability_.culprit) - 1] = '\0';
}

const char* OverlayState::VerdictLabel(ipc::StabilityVerdictCode code) {
    switch (code) {
        case ipc::StabilityVerdictCode::Stable:
            return "Stable";
        case ipc::StabilityVerdictCode::GpuBound:
            return "GPU Bound";
        case ipc::StabilityVerdictCode::CpuBound:
            return "CPU Bottleneck";
        case ipc::StabilityVerdictCode::BackgroundInterference:
            return "Background Hog";
        case ipc::StabilityVerdictCode::MemoryOrPagingHitch:
            return "VRAM/RAM Hitch";
        case ipc::StabilityVerdictCode::PacingJitter:
            return "Pacing Jitter";
        case ipc::StabilityVerdictCode::ScanoutCadenceDrift:
            return "Scanout Drift";
        case ipc::StabilityVerdictCode::Unknown:
        default:
            return "Analyzing";
    }
}

void OverlayState::CycleHudMode() {
    switch (hud_mode_) {
        case ipc::OverlayHudMode::Mini:
            SetHudMode(ipc::OverlayHudMode::Graph);
            break;
        case ipc::OverlayHudMode::Graph:
            SetHudMode(ipc::OverlayHudMode::Hidden);
            break;
        case ipc::OverlayHudMode::Hidden:
        default:
            SetHudMode(ipc::OverlayHudMode::Mini);
            break;
    }
}

bool MatchOverlayChord(uint32_t preset, uint16_t buttons, uint8_t left_trigger, uint8_t right_trigger) {
    constexpr uint16_t kGuide = 0x0400u;
    constexpr uint16_t kA = 0x1000u;
    constexpr uint16_t kLB = 0x0100u;
    constexpr uint16_t kRB = 0x0200u;
    constexpr uint16_t kBack = 0x0020u;
    constexpr uint16_t kStart = 0x0010u;
    constexpr uint8_t kTriggerThreshold = 128u;

    const bool guide_a = (buttons & (kGuide | kA)) == (kGuide | kA);
    const bool lb_rb_back = (buttons & (kLB | kRB | kBack)) == (kLB | kRB | kBack);
    const bool lb_rb_start = (buttons & (kLB | kRB | kStart)) == (kLB | kRB | kStart);
    const bool lt_rt_back =
        left_trigger >= kTriggerThreshold &&
        right_trigger >= kTriggerThreshold &&
        (buttons & kBack) == kBack;

    switch (static_cast<ipc::OverlayChordPreset>(preset)) {
        case ipc::OverlayChordPreset::BumperBack:
            return lb_rb_back;
        case ipc::OverlayChordPreset::BumperStart:
            return lb_rb_start;
        case ipc::OverlayChordPreset::TriggerBack:
            return lt_rt_back;
        case ipc::OverlayChordPreset::GuideConfirm:
            return guide_a;
        case ipc::OverlayChordPreset::Default:
        default:
            return guide_a || lb_rb_back;
    }
}

const char* OverlayChordLabel(uint32_t preset, bool playstation_glyphs) {
    switch (static_cast<ipc::OverlayChordPreset>(preset)) {
        case ipc::OverlayChordPreset::BumperStart:
            return playstation_glyphs ? "L1+R1+Options" : "LB+RB+Start";
        case ipc::OverlayChordPreset::TriggerBack:
            return playstation_glyphs ? "L2+R2+Create" : "LT+RT+Back";
        case ipc::OverlayChordPreset::GuideConfirm:
            return playstation_glyphs ? "PS+Cross" : "Guide+A";
        case ipc::OverlayChordPreset::BumperBack:
        case ipc::OverlayChordPreset::Default:
        default:
            return playstation_glyphs ? "L1+R1+Create" : "LB+RB+Back";
    }
}

} // namespace consolemode
