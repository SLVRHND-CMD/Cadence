#include "cadence/ipc_client.h"

#include <atomic>
#include <chrono>
#include <utility>

#ifdef _WIN32
#include <windows.h>
#endif

namespace cadence {

IpcClient::~IpcClient() {
    Disconnect();
}

ipc::PacingMode IpcClient::SanitizePacingMode(uint32_t raw_mode) {
    switch (static_cast<ipc::PacingMode>(raw_mode)) {
        case ipc::PacingMode::HybridWait:
        case ipc::PacingMode::WaitableSwapChain:
        case ipc::PacingMode::BusyWait:
            return static_cast<ipc::PacingMode>(raw_mode);
        default:
            return ipc::PacingMode::HybridWait;
    }
}

uint32_t IpcClient::SanitizeFeatureFlags(uint32_t raw_flags) {
    return raw_flags & ipc::kKnownFeatureFlagsMask;
}

uint32_t IpcClient::SanitizeOverlayChordPreset(uint32_t raw_preset) {
    return raw_preset <= static_cast<uint32_t>(ipc::OverlayChordPreset::GuideConfirm)
        ? raw_preset
        : static_cast<uint32_t>(ipc::OverlayChordPreset::Default);
}

uint32_t IpcClient::SanitizeOverlayKeyboardHotkey(uint32_t raw_hotkey) {
    return raw_hotkey <= static_cast<uint32_t>(ipc::OverlayKeyboardHotkey::AltF8)
        ? raw_hotkey
        : static_cast<uint32_t>(ipc::OverlayKeyboardHotkey::AltC);
}

ipc::StabilityVerdictCode IpcClient::SanitizeStabilityVerdict(uint32_t raw_code) {
    return raw_code <= static_cast<uint32_t>(ipc::StabilityVerdictCode::ScanoutCadenceDrift)
        ? static_cast<ipc::StabilityVerdictCode>(raw_code)
        : ipc::StabilityVerdictCode::Unknown;
}

uint64_t IpcClient::NowMs() const {
    if (timestamp_provider_) {
        return timestamp_provider_();
    }
#ifdef _WIN32
    return GetTickCount64();
#else
    const auto now = std::chrono::steady_clock::now().time_since_epoch();
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(now).count());
#endif
}

bool IpcClient::Connect() {
    if (block_ != nullptr) {
        return true;
    }

#ifdef _WIN32
    current_pid_ = GetCurrentProcessId();
    HANDLE mapping = OpenFileMappingW(
        FILE_MAP_READ | FILE_MAP_WRITE,
        FALSE,
        ipc::kSharedMemoryName);
    if (mapping == nullptr) {
        return false;
    }

    void* view = MapViewOfFile(
        mapping,
        FILE_MAP_READ | FILE_MAP_WRITE,
        0,
        0,
        sizeof(ipc::IpcBlock));
    if (view == nullptr) {
        CloseHandle(mapping);
        return false;
    }

    auto* candidate = static_cast<volatile ipc::IpcBlock*>(view);
    if (candidate->magic != ipc::kIpcMagic || candidate->version != ipc::kIpcVersion) {
        UnmapViewOfFile(view);
        CloseHandle(mapping);
        return false;
    }

    mapping_handle_ = mapping;
    block_ = candidate;
    owns_mapping_ = true;
    return true;
#else
    return false;
#endif
}

bool IpcClient::AttachExternalBlock(
    ipc::IpcBlock* block,
    uint32_t current_pid,
    TimestampProvider timestamp_provider) {
    Disconnect();

    if (block == nullptr || block->magic != ipc::kIpcMagic || block->version != ipc::kIpcVersion) {
        return false;
    }

    block_ = block;
    current_pid_ = current_pid;
    owns_mapping_ = false;
    mapping_handle_ = nullptr;
    timestamp_provider_ = std::move(timestamp_provider);
    return true;
}

void IpcClient::Disconnect() {
    if (block_ != nullptr) {
        if (block_->hooked_pid == current_pid_) {
            block_->hooked_pid = 0;
            block_->graphics_api = static_cast<uint32_t>(ipc::GraphicsApi::Unknown);
            block_->avg_fps_x100 = 0;
            block_->last_frametime_us = 0;
            block_->active_flags = 0;
            block_->last_work_time_us = 0;
            block_->avg_work_time_us = 0;
            block_->p99_frametime_us = 0;
            block_->one_percent_low_x100 = 0;
            block_->hitch_count = 0;
            block_->budget_overrun_count = 0;
            block_->headroom_percent_x10 = 0;
            block_->frametime_jitter_us = 0;
            block_->scanout_judder_count = 0;
            block_->scanout_jitter_us = 0;
            block_->gpu_wait_time_us = 0;
            block_->active_sync_interval = 0;
            block_->gpu_exec_time_us = 0;
            block_->gpu_exec_status = 0;
            block_->present_diag_flags = 0;
            block_->raw_sync_interval = 0;
            block_->avg_scanout_interval_us = 0;
        }
#ifdef _WIN32
        if (owns_mapping_) {
            UnmapViewOfFile(const_cast<ipc::IpcBlock*>(block_));
        }
#endif
        block_ = nullptr;
    }

#ifdef _WIN32
    if (owns_mapping_ && mapping_handle_ != nullptr) {
        CloseHandle(static_cast<HANDLE>(mapping_handle_));
    }
#endif
    mapping_handle_ = nullptr;
    owns_mapping_ = false;
    current_pid_ = 0;
    timestamp_provider_ = {};
}

HookConfigSnapshot IpcClient::ReadConfig() {
    HookConfigSnapshot snapshot{};
    if (block_ == nullptr && !Connect()) {
        return snapshot;
    }

    auto* raw = const_cast<ipc::IpcBlock*>(block_);
    std::atomic_ref<uint32_t> seq_ref(raw->config_sequence);

    // Odd/even seqlock: host writes an odd sequence before mutating bytes 12..31, 184..187, and 204..211,
    // and publishes an even sequence afterward. Retry briefly if a host write is in flight.
    for (int attempt = 0; attempt < 4; ++attempt) {
        const uint32_t seq1 = seq_ref.load(std::memory_order_acquire);
        if ((seq1 & 1u) != 0u) {
            continue;
        }

        const uint32_t target_pid = block_->target_pid;
        const uint32_t fps_num = block_->target_fps_num;
        const uint32_t fps_den = block_->target_fps_den;
        const uint32_t pacing_mode = block_->pacing_mode;
        const uint32_t flags = block_->flags;
        const uint32_t target_sync_interval = block_->target_sync_interval;
        const uint32_t overlay_chord_preset = block_->overlay_chord_preset;
        const uint32_t overlay_keyboard_hotkey = block_->overlay_keyboard_hotkey;

        std::atomic_thread_fence(std::memory_order_acquire);
        const uint32_t seq2 = seq_ref.load(std::memory_order_acquire);
        if (seq1 == seq2) {
            snapshot.applies_to_this_process = (target_pid == 0 || target_pid == current_pid_);
            snapshot.config_sequence = seq1;
            if (snapshot.applies_to_this_process) {
                snapshot.target_fps_num = fps_num;
                snapshot.target_fps_den = fps_den == 0 ? 1u : fps_den;
                snapshot.pacing_mode = SanitizePacingMode(pacing_mode);
                snapshot.flags = SanitizeFeatureFlags(flags);
                snapshot.target_sync_interval = target_sync_interval;
                snapshot.overlay_chord_preset = SanitizeOverlayChordPreset(overlay_chord_preset);
                snapshot.overlay_keyboard_hotkey = SanitizeOverlayKeyboardHotkey(overlay_keyboard_hotkey);
            }
            return snapshot;
        }
    }

    // Host write remained in flight; leave config_sequence == 0 so hook_runtime retries next Present.
    return snapshot;
}

StabilityOverlaySnapshot IpcClient::ReadStabilitySnapshot() {
    StabilityOverlaySnapshot snap{};
    if (block_ == nullptr && !Connect()) {
        return snap;
    }

    auto* raw = const_cast<ipc::IpcBlock*>(block_);
    std::atomic_ref<uint32_t> seq_ref(raw->stability_sequence);

    // Odd/even seqlock: host writes an odd sequence before mutating bytes 140..183
    // and publishes an even sequence afterward. Retry briefly if a host write is in flight.
    for (int attempt = 0; attempt < 4; ++attempt) {
        const uint32_t seq1 = seq_ref.load(std::memory_order_acquire);
        if ((seq1 & 1u) != 0u) {
            continue;
        }

        const uint32_t target_pid = block_->target_pid;
        const uint32_t status_code = block_->stability_status_code;
        const uint32_t stability_flags = block_->stability_flags;
        const uint32_t recommended_fps = block_->stability_recommended_fps;
        char culprit[sizeof(snap.culprit)]{};
        for (size_t i = 0; i < sizeof(culprit); ++i) {
            culprit[i] = block_->stability_culprit[i];
        }

        std::atomic_thread_fence(std::memory_order_acquire);
        const uint32_t seq2 = seq_ref.load(std::memory_order_acquire);
        if (seq1 == seq2) {
            if (target_pid != 0 && target_pid != current_pid_) {
                return snap;
            }
            snap.verdict = SanitizeStabilityVerdict(status_code);
            snap.stability_flags = stability_flags;
            snap.recommended_fps = recommended_fps;
            for (size_t i = 0; i < sizeof(snap.culprit); ++i) {
                snap.culprit[i] = culprit[i];
            }
            snap.culprit[sizeof(snap.culprit) - 1] = '\0';
            return snap;
        }
    }

    // Host write remained in flight; return empty snapshot so caller retries next poll.
    return snap;
}

void IpcClient::WriteTelemetry(
    ipc::GraphicsApi api,
    const PacerTelemetry& telemetry,
    uint32_t active_flags) {
    if (block_ == nullptr && !Connect()) {
        return;
    }

    block_->hooked_pid = current_pid_;
    block_->graphics_api = static_cast<uint32_t>(api);
    block_->frame_count = telemetry.frame_count;
    block_->last_frametime_us = telemetry.last_frametime_us;
    block_->avg_fps_x100 = telemetry.avg_fps_x100;
    block_->active_flags = active_flags;
    block_->last_work_time_us = telemetry.last_work_time_us;
    block_->avg_work_time_us = telemetry.avg_work_time_us;
    block_->p99_frametime_us = telemetry.p99_frametime_us;
    block_->one_percent_low_x100 = telemetry.one_percent_low_x100;
    block_->hitch_count = telemetry.hitch_count;
    block_->budget_overrun_count = telemetry.budget_overrun_count;
    block_->headroom_percent_x10 = telemetry.headroom_percent_x10;
    block_->frametime_jitter_us = telemetry.frametime_jitter_us;
    block_->scanout_judder_count = telemetry.scanout_judder_count;
    block_->scanout_jitter_us = telemetry.scanout_jitter_us;
    block_->gpu_wait_time_us = telemetry.gpu_wait_time_us;
    block_->active_sync_interval = telemetry.active_sync_interval;
    block_->gpu_exec_time_us = telemetry.gpu_exec_time_us;
    block_->gpu_exec_status = telemetry.gpu_exec_status;
    block_->present_diag_flags = telemetry.present_diag_flags;
    block_->raw_sync_interval = telemetry.raw_sync_interval;
    block_->avg_scanout_interval_us = telemetry.avg_scanout_interval_us;
    std::atomic_thread_fence(std::memory_order_release);
    block_->heartbeat_ms = NowMs();
}

void IpcClient::WriteOverlayOverride(
    uint32_t seq,
    uint32_t fps_num,
    uint32_t fps_den,
    ipc::PacingMode mode,
    ipc::OverlayHudMode hud_mode,
    bool visible) {
    if (block_ == nullptr && !Connect()) {
        return;
    }

    block_->overlay_target_fps_num = fps_num;
    block_->overlay_target_fps_den = fps_den == 0u ? 1u : fps_den;
    block_->overlay_pacing_mode = static_cast<uint32_t>(mode);
    block_->overlay_hud_mode = static_cast<uint32_t>(hud_mode);
    block_->overlay_visible = visible ? 1u : 0u;

    auto* raw = const_cast<ipc::IpcBlock*>(block_);
    std::atomic_ref<uint32_t>(raw->overlay_command_sequence).store(seq, std::memory_order_release);
}

} // namespace cadence
