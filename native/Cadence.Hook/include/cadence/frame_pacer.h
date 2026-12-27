#pragma once

#include "cadence/ipc_protocol.h"

#include <array>
#include <cstdint>
#include <functional>

namespace cadence {

struct PacerTelemetry {
    uint64_t frame_count = 0;
    uint64_t last_frametime_us = 0;
    uint32_t avg_fps_x100 = 0;

    // Pre-sleep work and Stability Guard metrics
    uint64_t last_work_time_us = 0;
    uint64_t avg_work_time_us = 0;
    uint64_t p99_frametime_us = 0;
    uint32_t one_percent_low_x100 = 0;
    uint32_t hitch_count = 0;
    uint32_t budget_overrun_count = 0;
    uint32_t headroom_percent_x10 = 0;
    uint32_t frametime_jitter_us = 0;

    // VRR & scanout telemetry extensions
    uint32_t scanout_judder_count = 0;
    uint32_t scanout_jitter_us = 0;
    uint32_t gpu_wait_time_us = 0;
    uint32_t active_sync_interval = 0;

    // Opt-in per-frame GPU execution timestamp telemetry (strictly separate from gpu_wait_time_us)
    uint32_t gpu_exec_time_us = 0;
    uint32_t gpu_exec_status = 0;

    // Read-only presentation & VRR path diagnostics
    uint32_t present_diag_flags = 0;
    uint32_t raw_sync_interval = 0;
    uint32_t avg_scanout_interval_us = 0;
};

class FramePacer {
public:
    using ClockFn = std::function<int64_t()>;      // Returns monotonic time in nanoseconds
    using SleepFn = std::function<void(int64_t)>;  // Sleeps for requested nanoseconds

    FramePacer();
    FramePacer(ClockFn clock_fn, SleepFn sleep_fn);

    void Configure(uint32_t fps_num, uint32_t fps_den, ipc::PacingMode mode);
    void Reset();

    void SetFrameGenAware(bool enabled) { frame_gen_aware_ = enabled; }
    void SetTargetSyncInterval(uint32_t interval) { target_sync_interval_ = interval; }
    void SetActiveSyncInterval(uint32_t interval) { active_sync_interval_ = interval; }
    void SetPresentDiagnostics(uint32_t diag_flags, uint32_t raw_sync_interval) {
        present_diag_flags_ = diag_flags & ipc::kKnownPresentDiagFlagsMask;
        raw_sync_interval_ = raw_sync_interval;
    }
    void SetGpuExecutionSample(uint32_t gpu_exec_us, ipc::GpuExecStatusCode status) {
        gpu_exec_time_us_ = status == ipc::GpuExecStatusCode::Available ? gpu_exec_us : 0u;
        gpu_exec_status_ = static_cast<uint32_t>(status);
    }

    // True when FG coordination is enabled and entry arrives within < 35% of base interval
    // since the immediately preceding Present().
    bool ShouldSkipForFrameGen(int64_t entry_now_ns) const;

    // True when adaptive serial->pipelined GPU sync has shifted to 1-frame pipelining.
    bool UsePipelinedGpuSync() const { return use_pipelined_gpu_sync_; }

    // Computes exact target frame interval in nanoseconds (0 when uncapped).
    static int64_t ComputeTargetIntervalNs(uint32_t fps_num, uint32_t fps_den);

    // Marks the start of CPU/GPU work for the next frame (e.g., right after a post-Present waitable wait)
    // so display/queue wait latency is excluded from measured work time and budget overruns.
    void MarkFrameWorkStart();

    // Executes pacing wait at Present() boundary and updates telemetry.
    // Wall-clock elapsed time since last Present() (or MarkFrameWorkStart()) includes any GPU wait run immediately before Pace().
    void Pace(uint64_t gpu_wait_us = 0, bool is_fg_interpolated = false);

    // Records a physical scanout timestamp and refresh counter from GetFrameStatistics (or fallback QPC).
    void RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats);

    int64_t TargetIntervalNs() const { return target_interval_ns_; }
    ipc::PacingMode Mode() const { return mode_; }
    PacerTelemetry Telemetry() const;

private:
    static int64_t DefaultClockNs();
    static void DefaultSleepNs(int64_t ns);

    ClockFn clock_fn_;
    SleepFn sleep_fn_;

    int64_t target_interval_ns_ = 0;
    ipc::PacingMode mode_ = ipc::PacingMode::HybridWait;
    bool frame_gen_aware_ = false;
    uint32_t target_sync_interval_ = 0;
    uint32_t active_sync_interval_ = 0;
    uint32_t gpu_exec_time_us_ = 0;
    uint32_t gpu_exec_status_ = 0;
    uint32_t present_diag_flags_ = 0;
    uint32_t raw_sync_interval_ = 0;

    int64_t next_deadline_ns_ = 0;
    int64_t last_present_ns_ = 0;
    int64_t last_work_start_ns_ = 0;
    int64_t last_any_present_ns_ = 0;
    uint64_t frame_count_ = 0;
    uint64_t last_frametime_us_ = 0;
    uint64_t last_work_time_us_ = 0;
    uint32_t hitch_count_ = 0;
    uint32_t budget_overrun_count_ = 0;

    // Adaptive serial -> 1-frame pipelined GPU sync state
    bool use_pipelined_gpu_sync_ = false;
    uint32_t serial_over_budget_streak_ = 0;
    uint32_t serial_clean_streak_ = 0;

    // Scanout telemetry state
    bool has_last_scanout_ = false;
    bool last_scanout_is_hardware_ = false;
    int64_t last_scanout_qpc_ns_ = 0;
    uint32_t last_present_refresh_count_ = 0;
    uint32_t scanout_judder_count_ = 0;

    static constexpr size_t kWindowSize = 32;
    static constexpr size_t kP99WindowSize = 300;

    std::array<int64_t, kWindowSize> frametime_window_ns_{};
    size_t window_index_ = 0;
    size_t window_count_ = 0;

    std::array<int64_t, kWindowSize> work_window_ns_{};
    size_t work_index_ = 0;
    size_t work_count_ = 0;

    std::array<uint64_t, kWindowSize> gpu_wait_window_us_{};
    size_t gpu_wait_index_ = 0;
    size_t gpu_wait_count_ = 0;

    std::array<int64_t, kWindowSize> scanout_window_ns_{};
    size_t scanout_index_ = 0;
    size_t scanout_count_ = 0;

    std::array<int64_t, kP99WindowSize> p99_window_ns_{};
    size_t p99_index_ = 0;
    size_t p99_count_ = 0;
};

} // namespace cadence
