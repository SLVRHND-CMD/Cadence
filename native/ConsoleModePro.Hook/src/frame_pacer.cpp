#include "consolemode/frame_pacer.h"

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

namespace consolemode {

namespace {
constexpr int64_t kNsPerSecond = 1'000'000'000LL;
constexpr int64_t kSpinMarginNs = 1'500'000LL; // 1.5 ms hybrid spin-wait margin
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
    return static_cast<int64_t>(interval);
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
    frame_count_ = 0;
    last_frametime_us_ = 0;
    last_work_time_us_ = 0;
    hitch_count_ = 0;
    budget_overrun_count_ = 0;

    frametime_window_ns_.fill(0);
    window_index_ = 0;
    window_count_ = 0;

    work_window_ns_.fill(0);
    work_index_ = 0;
    work_count_ = 0;

    p99_window_ns_.fill(0);
    p99_index_ = 0;
    p99_count_ = 0;
}

void FramePacer::Pace() {
    int64_t now = clock_fn_();
    const int64_t entry_now = now;

    if (last_present_ns_ != 0 && entry_now >= last_present_ns_) {
        const int64_t work_ns = entry_now - last_present_ns_;
        last_work_time_us_ = static_cast<uint64_t>(work_ns / 1000LL);
        work_window_ns_[work_index_] = work_ns;
        work_index_ = (work_index_ + 1) % kWindowSize;
        if (work_count_ < kWindowSize) {
            ++work_count_;
        }

        if (target_interval_ns_ > 0 &&
            work_ns > target_interval_ns_ + (target_interval_ns_ / 20)) {
            ++budget_overrun_count_;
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

        frametime_window_ns_[window_index_] = delta_ns;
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
    ++frame_count_;
}

PacerTelemetry FramePacer::Telemetry() const {
    PacerTelemetry t{};
    t.frame_count = frame_count_;
    t.last_frametime_us = last_frametime_us_;
    t.last_work_time_us = last_work_time_us_;
    t.hitch_count = hitch_count_;
    t.budget_overrun_count = budget_overrun_count_;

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

} // namespace consolemode
