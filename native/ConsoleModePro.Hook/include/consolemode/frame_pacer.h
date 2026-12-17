#pragma once

#include "consolemode/ipc_protocol.h"

#include <array>
#include <cstdint>
#include <functional>

namespace consolemode {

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
};

class FramePacer {
public:
    using ClockFn = std::function<int64_t()>;      // Returns monotonic time in nanoseconds
    using SleepFn = std::function<void(int64_t)>;  // Sleeps for requested nanoseconds

    FramePacer();
    FramePacer(ClockFn clock_fn, SleepFn sleep_fn);

    void Configure(uint32_t fps_num, uint32_t fps_den, ipc::PacingMode mode);
    void Reset();

    // Computes exact target frame interval in nanoseconds (0 when uncapped).
    static int64_t ComputeTargetIntervalNs(uint32_t fps_num, uint32_t fps_den);

    // Executes pacing wait at Present() boundary and updates telemetry.
    void Pace();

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

    int64_t next_deadline_ns_ = 0;
    int64_t last_present_ns_ = 0;
    uint64_t frame_count_ = 0;
    uint64_t last_frametime_us_ = 0;
    uint64_t last_work_time_us_ = 0;
    uint32_t hitch_count_ = 0;
    uint32_t budget_overrun_count_ = 0;

    static constexpr size_t kWindowSize = 32;
    static constexpr size_t kP99WindowSize = 300;

    std::array<int64_t, kWindowSize> frametime_window_ns_{};
    size_t window_index_ = 0;
    size_t window_count_ = 0;

    std::array<int64_t, kWindowSize> work_window_ns_{};
    size_t work_index_ = 0;
    size_t work_count_ = 0;

    std::array<int64_t, kP99WindowSize> p99_window_ns_{};
    size_t p99_index_ = 0;
    size_t p99_count_ = 0;
};

} // namespace consolemode
