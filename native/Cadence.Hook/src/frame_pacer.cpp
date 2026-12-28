#include "cadence/frame_pacer.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <thread>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#ifndef CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 0x00000002
#endif
#endif

#if defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
#include <immintrin.h>
#define CM_CPU_PAUSE() _mm_pause()
#elif defined(__x86_64__) || defined(__i386__)
#include <immintrin.h>
#define CM_CPU_PAUSE() _mm_pause()
#else
#define CM_CPU_PAUSE() std::this_thread::yield()
#endif

namespace cadence {

namespace {
constexpr int64_t kNsPerSecond = 1'000'000'000LL;
constexpr int64_t kSpinMarginNs = 1'500'000LL; // 1.5 ms hybrid spin-wait margin
constexpr int64_t kMaxTargetIntervalNs = 10'000'000'000LL; // 10 s cap (0.1 FPS floor) prevents int64 overflow UB
} // namespace

FramePacer::FramePacer()
    : clock_fn_(DefaultClockNs), sleep_fn_(DefaultSleepNs) {}

FramePacer::FramePacer(ClockFn clock_fn, SleepFn sleep_fn)
    : clock_fn_(std::move(clock_fn)), sleep_fn_(std::move(sleep_fn)) {}

int64_t FramePacer::ComputeTargetIntervalNs(uint32_t fps_num, uint32_t fps_den) {
    if (fps_num == 0 || fps_den == 0) {
        return 0;
    }

    // Use 64-bit integer arithmetic with rounding to nearest nanosecond.
    const uint64_t numerator = static_cast<uint64_t>(kNsPerSecond) * static_cast<uint64_t>(fps_den);
    const uint64_t interval = (numerator + (fps_num / 2u)) / static_cast<uint64_t>(fps_num);
    return static_cast<int64_t>(std::min<uint64_t>(interval, static_cast<uint64_t>(kMaxTargetIntervalNs)));
}

void FramePacer::Configure(uint32_t fps_num, uint32_t fps_den, ipc::PacingMode mode) {
    const int64_t new_interval = ComputeTargetIntervalNs(fps_num, fps_den);
    if (new_interval != target_interval_ns_ || mode != mode_) {
        target_interval_ns_ = new_interval;
        mode_ = mode;
        next_deadline_ns_ = 0;
    }
}

void FramePacer::Reset() {
    next_deadline_ns_ = 0;
    last_present_ns_ = 0;
    last_work_start_ns_ = 0;
    last_any_present_ns_ = 0;
    frame_count_ = 0;
    last_frametime_us_ = 0;
    last_work_time_us_ = 0;
    hitch_count_ = 0;
    budget_overrun_count_ = 0;
    gpu_exec_time_us_ = 0;
    gpu_exec_status_ = 0;
    present_diag_flags_ = 0;
    raw_sync_interval_ = 0;

    use_pipelined_gpu_sync_ = false;
    serial_over_budget_streak_ = 0;
    serial_clean_streak_ = 0;

    has_last_scanout_ = false;
    last_scanout_is_hardware_ = false;
    last_scanout_qpc_ns_ = 0;
    last_present_refresh_count_ = 0;
    scanout_judder_count_ = 0;

    frametime_window_ns_.fill(0);
    window_index_ = 0;
    window_count_ = 0;

    work_window_ns_.fill(0);
    work_index_ = 0;
    work_count_ = 0;

    gpu_wait_window_us_.fill(0);
    gpu_wait_index_ = 0;
    gpu_wait_count_ = 0;

    scanout_window_ns_.fill(0);
    scanout_index_ = 0;
    scanout_count_ = 0;

    p99_window_ns_.fill(0);
    p99_index_ = 0;
    p99_count_ = 0;
}

bool FramePacer::ShouldSkipForFrameGen(int64_t entry_now_ns) const {
    if (!frame_gen_aware_ || target_interval_ns_ <= 0 || last_any_present_ns_ == 0) {
        return false;
    }

    if (entry_now_ns < last_any_present_ns_) {
        return false;
    }

    const int64_t delta_ns = entry_now_ns - last_any_present_ns_;
    const int64_t threshold_ns = (target_interval_ns_ * 35LL) / 100LL;
    return delta_ns < threshold_ns;
}

void FramePacer::MarkFrameWorkStart() {
    last_work_start_ns_ = clock_fn_();
}

void FramePacer::Pace(uint64_t gpu_wait_us, bool is_fg_interpolated) {
    int64_t now = clock_fn_();
    const int64_t entry_now = now;

    if (is_fg_interpolated) {
        if (last_any_present_ns_ != 0 && now >= last_any_present_ns_) {
            const int64_t delta_ns = now - last_any_present_ns_;
            last_frametime_us_ = static_cast<uint64_t>(delta_ns / 1000LL);
            frametime_window_ns_[window_index_] = delta_ns;
            window_index_ = (window_index_ + 1) % kWindowSize;
            if (window_count_ < kWindowSize) {
                ++window_count_;
            }
        }
        last_any_present_ns_ = now;
        ++frame_count_;
        return;
    }

    if (last_present_ns_ != 0 || gpu_wait_us > 0) {
        gpu_wait_window_us_[gpu_wait_index_] = gpu_wait_us;
        gpu_wait_index_ = (gpu_wait_index_ + 1) % kWindowSize;
        if (gpu_wait_count_ < kWindowSize) {
            ++gpu_wait_count_;
        }
    }

    const int64_t work_origin_ns = (last_work_start_ns_ != 0) ? last_work_start_ns_ : last_present_ns_;
    if (work_origin_ns != 0 && entry_now >= work_origin_ns) {
        const int64_t work_ns = entry_now - work_origin_ns;
        last_work_time_us_ = static_cast<uint64_t>(work_ns / 1000LL);
        work_window_ns_[work_index_] = work_ns;
        work_index_ = (work_index_ + 1) % kWindowSize;
        if (work_count_ < kWindowSize) {
            ++work_count_;
        }

        if (target_interval_ns_ > 0) {
            if (work_ns > target_interval_ns_ + (target_interval_ns_ / 20)) {
                ++budget_overrun_count_;
            }

            // Adaptive serial -> 1-frame pipelined GPU sync hysteresis.
            // Switch to pipelined after 8 consecutive frames > 105% budget;
            // recover to serial after 16 consecutive frames < 90% budget.
            const int64_t over_threshold_ns = (target_interval_ns_ * 105LL) / 100LL;
            const int64_t clean_threshold_ns = (target_interval_ns_ * 90LL) / 100LL;
            if (work_ns > over_threshold_ns) {
                ++serial_over_budget_streak_;
                serial_clean_streak_ = 0;
                if (!use_pipelined_gpu_sync_ && serial_over_budget_streak_ >= 8u) {
                    use_pipelined_gpu_sync_ = true;
                    serial_over_budget_streak_ = 0;
                }
            } else if (work_ns < clean_threshold_ns) {
                serial_over_budget_streak_ = 0;
                if (use_pipelined_gpu_sync_) {
                    ++serial_clean_streak_;
                    if (serial_clean_streak_ >= 16u) {
                        use_pipelined_gpu_sync_ = false;
                        serial_clean_streak_ = 0;
                    }
                }
            } else {
                serial_over_budget_streak_ = 0;
                serial_clean_streak_ = 0;
            }
        }
    }

    if (target_interval_ns_ > 0) {
        if (next_deadline_ns_ == 0) {
            next_deadline_ns_ = now + target_interval_ns_;
        } else {
            // If we fell behind by more than 1 full frame (e.g., loading screen or hitch),
            // re-anchor the deadline instead of bursting catch-up frames.
            if (now > next_deadline_ns_ + target_interval_ns_) {
                next_deadline_ns_ = now;
            }

            if (now < next_deadline_ns_) {
                if (mode_ != ipc::PacingMode::BusyWait) {
                    const int64_t remaining = next_deadline_ns_ - now;
                    if (remaining > kSpinMarginNs) {
                        sleep_fn_(remaining - kSpinMarginNs);
                        now = clock_fn_();
                    }
                }

                // Sub-millisecond spin-wait finish for flat frame pacing.
                while (now < next_deadline_ns_) {
                    CM_CPU_PAUSE();
                    now = clock_fn_();
                }
            }

            next_deadline_ns_ += target_interval_ns_;
        }
    } else {
        next_deadline_ns_ = 0;
    }

    if (last_present_ns_ != 0 && now >= last_present_ns_) {
        const int64_t delta_ns = now - last_present_ns_;
        last_frametime_us_ = static_cast<uint64_t>(delta_ns / 1000LL);

        if (target_interval_ns_ > 0) {
            if (delta_ns > (target_interval_ns_ * 3) / 2 && delta_ns >= 25'000'000LL) {
                ++hitch_count_;
            }
        } else if (window_count_ >= 8) {
            int64_t sum_ns = 0;
            for (size_t i = 0; i < window_count_; ++i) {
                sum_ns += frametime_window_ns_[i];
            }
            const int64_t mean_ns = sum_ns / static_cast<int64_t>(window_count_);
            if (delta_ns > mean_ns * 2 && delta_ns >= 33'333'333LL) {
                ++hitch_count_;
            }
        }

        const int64_t output_delta_ns =
            (frame_gen_aware_ && last_any_present_ns_ != 0 && now >= last_any_present_ns_)
                ? (now - last_any_present_ns_)
                : delta_ns;
        frametime_window_ns_[window_index_] = output_delta_ns;
        window_index_ = (window_index_ + 1) % kWindowSize;
        if (window_count_ < kWindowSize) {
            ++window_count_;
        }

        p99_window_ns_[p99_index_] = delta_ns;
        p99_index_ = (p99_index_ + 1) % kP99WindowSize;
        if (p99_count_ < kP99WindowSize) {
            ++p99_count_;
        }
    }

    last_present_ns_ = now;
    last_work_start_ns_ = 0;
    last_any_present_ns_ = now;
    ++frame_count_;
}

void FramePacer::RecordScanoutSample(int64_t scanout_qpc_ns, uint32_t present_refresh_count, bool is_hardware_stats) {
    if (scanout_qpc_ns <= 0) {
        return;
    }

    if (!has_last_scanout_ || is_hardware_stats != last_scanout_is_hardware_) {
        has_last_scanout_ = true;
        last_scanout_is_hardware_ = is_hardware_stats;
        last_scanout_qpc_ns_ = scanout_qpc_ns;
        last_present_refresh_count_ = present_refresh_count;
        scanout_window_ns_.fill(0);
        scanout_index_ = 0;
        scanout_count_ = 0;
        return;
    }

    // Ignore duplicate samples when DWM has not latched a new flip yet.
    if (scanout_qpc_ns == last_scanout_qpc_ns_ &&
        (!is_hardware_stats || present_refresh_count == last_present_refresh_count_)) {
        return;
    }

    const int64_t delta_ns = scanout_qpc_ns - last_scanout_qpc_ns_;
    const uint32_t refresh_delta =
        (is_hardware_stats && present_refresh_count >= last_present_refresh_count_)
            ? (present_refresh_count - last_present_refresh_count_)
            : 0u;

    last_scanout_qpc_ns_ = scanout_qpc_ns;
    last_present_refresh_count_ = present_refresh_count;

    if (delta_ns <= 0 || delta_ns > 500'000'000LL) {
        return;
    }

    scanout_window_ns_[scanout_index_] = delta_ns;
    scanout_index_ = (scanout_index_ + 1) % kWindowSize;
    if (scanout_count_ < kWindowSize) {
        ++scanout_count_;
    }

    // Suppress cadence-drift judder when Frame Gen output FPS exceeds 1.5x base target FPS.
    if (frame_gen_aware_ && target_interval_ns_ > 0 && window_count_ > 0) {
        int64_t total_ns = 0;
        for (size_t i = 0; i < window_count_; ++i) {
            total_ns += frametime_window_ns_[i];
        }
        if (total_ns > 0) {
            const double avg_interval_ns = static_cast<double>(total_ns) / static_cast<double>(window_count_);
            if (avg_interval_ns * 1.5 < static_cast<double>(target_interval_ns_)) {
                return;
            }
        }
    }

    if (target_sync_interval_ >= 1u && target_sync_interval_ <= 4u && is_hardware_stats && refresh_delta > 0u) {
        if (refresh_delta != target_sync_interval_) {
            ++scanout_judder_count_;
        }
    } else if (target_interval_ns_ > 0) {
        const int64_t deviation = std::abs(delta_ns - target_interval_ns_);
        if (deviation > target_interval_ns_ / 5) {
            ++scanout_judder_count_;
        }
    }
}

PacerTelemetry FramePacer::Telemetry() const {
    PacerTelemetry t{};
    t.frame_count = frame_count_;
    t.last_frametime_us = last_frametime_us_;
    t.last_work_time_us = last_work_time_us_;
    t.hitch_count = hitch_count_;
    t.budget_overrun_count = budget_overrun_count_;
    t.scanout_judder_count = scanout_judder_count_;
    t.active_sync_interval = active_sync_interval_;
    t.gpu_exec_time_us = gpu_exec_time_us_;
    t.gpu_exec_status = gpu_exec_status_;
    t.present_diag_flags = present_diag_flags_ & ~ipc::PresentDiagScanoutHardwareStats;
    if (has_last_scanout_ && last_scanout_is_hardware_) {
        t.present_diag_flags |= ipc::PresentDiagScanoutHardwareStats;
    }
    t.raw_sync_interval = raw_sync_interval_;

    if (window_count_ > 0) {
        int64_t total_ns = 0;
        for (size_t i = 0; i < window_count_; ++i) {
            total_ns += frametime_window_ns_[i];
        }
        if (total_ns > 0) {
            const double avg_fps =
                (static_cast<double>(window_count_) * static_cast<double>(kNsPerSecond)) /
                static_cast<double>(total_ns);
            t.avg_fps_x100 = static_cast<uint32_t>(avg_fps * 100.0 + 0.5);
        }

        if (window_count_ > 1) {
            const double mean_ns = static_cast<double>(total_ns) / static_cast<double>(window_count_);
            double abs_dev_sum = 0.0;
            for (size_t i = 0; i < window_count_; ++i) {
                abs_dev_sum += std::abs(static_cast<double>(frametime_window_ns_[i]) - mean_ns);
            }
            const double mad_ns = abs_dev_sum / static_cast<double>(window_count_);
            t.frametime_jitter_us = static_cast<uint32_t>(mad_ns / 1000.0 + 0.5);
        }
    }

    if (scanout_count_ > 0) {
        int64_t total_scan_ns = 0;
        for (size_t i = 0; i < scanout_count_; ++i) {
            total_scan_ns += scanout_window_ns_[i];
        }
        const double mean_scan_ns = static_cast<double>(total_scan_ns) / static_cast<double>(scanout_count_);
        t.avg_scanout_interval_us = static_cast<uint32_t>(mean_scan_ns / 1000.0 + 0.5);
        if (scanout_count_ > 1) {
            double abs_dev_sum = 0.0;
            for (size_t i = 0; i < scanout_count_; ++i) {
                abs_dev_sum += std::abs(static_cast<double>(scanout_window_ns_[i]) - mean_scan_ns);
            }
            t.scanout_jitter_us = static_cast<uint32_t>((abs_dev_sum / static_cast<double>(scanout_count_)) / 1000.0 + 0.5);
        }
    }

    if (gpu_wait_count_ > 0) {
        uint64_t total_gpu_us = 0;
        for (size_t i = 0; i < gpu_wait_count_; ++i) {
            total_gpu_us += gpu_wait_window_us_[i];
        }
        t.gpu_wait_time_us = static_cast<uint32_t>(total_gpu_us / gpu_wait_count_);
    }

    if (work_count_ > 0) {
        int64_t total_work_ns = 0;
        for (size_t i = 0; i < work_count_; ++i) {
            total_work_ns += work_window_ns_[i];
        }
        const int64_t avg_work_ns = total_work_ns / static_cast<int64_t>(work_count_);
        t.avg_work_time_us = static_cast<uint64_t>(avg_work_ns / 1000LL);

        if (target_interval_ns_ > 0 && avg_work_ns < target_interval_ns_) {
            const double ratio =
                static_cast<double>(target_interval_ns_ - avg_work_ns) /
                static_cast<double>(target_interval_ns_);
            const int64_t scaled = static_cast<int64_t>(ratio * 1000.0 + 0.5);
            t.headroom_percent_x10 = static_cast<uint32_t>(std::clamp<int64_t>(scaled, 0, 1000));
        }
    }

    if (p99_count_ > 0) {
        std::array<int64_t, kP99WindowSize> sorted{};
        std::copy_n(p99_window_ns_.begin(), p99_count_, sorted.begin());
        const size_t raw_idx = static_cast<size_t>(std::ceil(0.99 * static_cast<double>(p99_count_)));
        const size_t idx = (raw_idx == 0) ? 0 : std::min(raw_idx - 1, p99_count_ - 1);
        std::nth_element(
            sorted.begin(),
            sorted.begin() + static_cast<std::ptrdiff_t>(idx),
            sorted.begin() + static_cast<std::ptrdiff_t>(p99_count_));

        const int64_t p99_ns = sorted[idx];
        t.p99_frametime_us = static_cast<uint64_t>(p99_ns / 1000LL);
        if (p99_ns > 0) {
            const double one_pct_low = static_cast<double>(kNsPerSecond) / static_cast<double>(p99_ns);
            t.one_percent_low_x100 = static_cast<uint32_t>(one_pct_low * 100.0 + 0.5);
        }
    }

    return t;
}

namespace {
#if defined(_WIN32)
struct ThreadWaitableTimer {
    HANDLE handle = nullptr;

    ThreadWaitableTimer() {
        handle = CreateWaitableTimerExW(
            nullptr,
            nullptr,
            CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_ALL_ACCESS);
        if (handle == nullptr) {
            handle = CreateWaitableTimerW(nullptr, TRUE, nullptr);
        }
    }

    ~ThreadWaitableTimer() {
        if (handle != nullptr) {
            CloseHandle(handle);
            handle = nullptr;
        }
    }
};
#endif
} // namespace

int64_t FramePacer::DefaultClockNs() {
#if defined(_WIN32)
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
#else
    using Clock = std::chrono::steady_clock;
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               Clock::now().time_since_epoch())
        .count();
#endif
}

void FramePacer::DefaultSleepNs(int64_t ns) {
    if (ns <= 0) {
        return;
    }

#if defined(_WIN32)
    thread_local ThreadWaitableTimer timer;
    if (timer.handle != nullptr) {
        // Negative value in 100-nanosecond intervals = relative due time.
        const int64_t intervals_100ns = ns / 100LL;
        if (intervals_100ns > 0) {
            LARGE_INTEGER due{};
            due.QuadPart = -intervals_100ns;
            if (SetWaitableTimer(timer.handle, &due, 0, nullptr, nullptr, FALSE) != FALSE) {
                WaitForSingleObject(timer.handle, INFINITE);
                return;
            }
        }
    }
#endif

    std::this_thread::sleep_for(std::chrono::nanoseconds(ns));
}

} // namespace cadence
