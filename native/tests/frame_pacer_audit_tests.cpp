#include "cadence/frame_pacer.h"
#include "cadence/ipc_protocol.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <iostream>
#include <string>

namespace {

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

void ExpectMsg(bool cond, const std::string& msg) {
    Expect(cond, msg.c_str());
}

void TestLongRunDeadlineStabilityAndZeroDrift() {
    struct RateCase {
        uint32_t num;
        uint32_t den;
        const char* label;
    };

    constexpr RateCase kRates[] = {
        { 30u,   1u,   "30 FPS" },
        { 40u,   1u,   "40 FPS" },
        { 45u,   1u,   "45 FPS" },
        { 60u,   1u,   "60 FPS" },
        { 5994u, 100u, "59.94 NTSC" },
        { 3996u, 100u, "39.96 NTSC" },
        { 72u,   1u,   "72 FPS custom" },
    };

    constexpr int64_t kFrames = 5000;
    constexpr int64_t kAnchorNs = 1'000'000'000LL;
    constexpr int64_t kWorkNs = 5'000'000LL;
    constexpr int64_t kSpinStepNs = 100'000LL;

    for (const auto& rate : kRates) {
        const int64_t interval_ns = cadence::FramePacer::ComputeTargetIntervalNs(rate.num, rate.den);
        int64_t fake_now = kAnchorNs;
        int64_t expected_deadline = kAnchorNs;
        bool in_pace = false;
        bool entry_read = false;

        cadence::FramePacer pacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace && fake_now < expected_deadline) {
                    fake_now = std::min(fake_now + kSpinStepNs, expected_deadline);
                }
                return fake_now;
            },
            [&](int64_t ns) {
                fake_now += ns;
            });

        pacer.Configure(rate.num, rate.den, cadence::ipc::PacingMode::HybridWait);

        // Anchor frame (frame 0).
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        for (int64_t i = 1; i <= kFrames; ++i) {
            fake_now += kWorkNs;
            expected_deadline = kAnchorNs + i * interval_ns;
            in_pace = true;
            entry_read = false;
            pacer.Pace();
            in_pace = false;
        }

        const int64_t expected_final_ns = kAnchorNs + kFrames * interval_ns;
        ExpectMsg(
            fake_now == expected_final_ns,
            std::string(rate.label) + ": exact cumulative deadline after 5000 frames");

        const double exact_total_ns =
            static_cast<double>(kFrames) * 1'000'000'000.0 * static_cast<double>(rate.den) /
            static_cast<double>(rate.num);
        const double rounding_delta_ns =
            std::abs(static_cast<double>(fake_now - kAnchorNs) - exact_total_ns);
        ExpectMsg(
            rounding_delta_ns <= 2500.0,
            std::string(rate.label) + ": rounding drift <= 2500 ns (<= 0.5 ns/frame) over 5000 frames");

        const auto telemetry = pacer.Telemetry();
        const uint32_t expected_fps_x100 =
            static_cast<uint32_t>(std::llround((static_cast<double>(rate.num) * 100.0) / static_cast<double>(rate.den)));
        ExpectMsg(
            telemetry.frame_count == static_cast<uint64_t>(kFrames + 1),
            std::string(rate.label) + ": frame count matches");
        ExpectMsg(
            telemetry.avg_fps_x100 >= expected_fps_x100 - 1u &&
                telemetry.avg_fps_x100 <= expected_fps_x100 + 1u,
            std::string(rate.label) + ": avg_fps_x100 matches target within 0.01 FPS");
        ExpectMsg(
            telemetry.hitch_count == 0u && telemetry.budget_overrun_count == 0u,
            std::string(rate.label) + ": zero hitches and overruns");
    }
}

void TestHybridWaitSleepAccuracy() {
    constexpr int64_t kAnchorNs = 1'000'000'000LL;
    constexpr int64_t kTargetNs = 25'000'000LL;     // 40 FPS
    constexpr int64_t kSpinMarginNs = 1'500'000LL;  // 1.5 ms
    constexpr int64_t kSpinStepNs = 100'000LL;

    // 1. Early return (undersleep): sleep advances half of requested ns; spin completes the rest.
    {
        int64_t fake_now = kAnchorNs;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        int sleep_calls = 0;
        int64_t last_sleep_ns = 0;
        int post_sleep_polls = 0;
        bool in_pace = false;
        bool entry_read = false;

        cadence::FramePacer pacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace) {
                    ++post_sleep_polls;
                    if (fake_now < expected_deadline) {
                        fake_now = std::min(fake_now + kSpinStepNs, expected_deadline);
                    }
                }
                return fake_now;
            },
            [&](int64_t ns) {
                ++sleep_calls;
                last_sleep_ns = ns;
                fake_now += ns / 2;
            });

        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
        in_pace = true;
        entry_read = false;
        pacer.Pace(); // Anchor
        in_pace = false;

        fake_now += 5'000'000LL; // 20 ms remaining -> sleep request = 18.5 ms, wakes after 9.25 ms
        post_sleep_polls = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        Expect(sleep_calls == 1, "Undersleep: sleep_fn invoked once");
        Expect(last_sleep_ns == 20'000'000LL - kSpinMarginNs, "Undersleep: requested remaining - 1.5 ms");
        Expect(post_sleep_polls > 15, "Undersleep: spin loop absorbs early wake remainder");
        Expect(fake_now == expected_deadline, "Undersleep: exits exactly at deadline");
        Expect(pacer.Telemetry().last_frametime_us == 25'000u, "Undersleep: frametime is 25 ms");
    }

    // 2. On-time return: sleep returns right at deadline - 1.5 ms; spin covers the 1.5 ms margin.
    {
        int64_t fake_now = kAnchorNs;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        int sleep_calls = 0;
        int64_t last_sleep_ns = 0;
        int post_sleep_polls = 0;
        bool in_pace = false;
        bool entry_read = false;

        cadence::FramePacer pacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace) {
                    ++post_sleep_polls;
                    if (fake_now < expected_deadline) {
                        fake_now = std::min(fake_now + kSpinStepNs, expected_deadline);
                    }
                }
                return fake_now;
            },
            [&](int64_t ns) {
                ++sleep_calls;
                last_sleep_ns = ns;
                fake_now += ns;
            });

        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
        in_pace = true;
        entry_read = false;
        pacer.Pace(); // Anchor
        in_pace = false;

        fake_now += 5'000'000LL;
        post_sleep_polls = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        Expect(sleep_calls == 1, "On-time: sleep_fn invoked once");
        Expect(last_sleep_ns == 18'500'000LL, "On-time: sleep_fn requested 18.5 ms");
        Expect(post_sleep_polls == 15, "On-time: spin covers exact 1.5 ms margin in 15x100 us steps");
        Expect(fake_now == expected_deadline, "On-time: exits exactly at deadline");
        Expect(pacer.Telemetry().last_frametime_us == 25'000u, "On-time: frametime is 25 ms");
    }

    // 3. Late return (oversleep < 1 interval): 0 spin iterations, frametime reflects oversleep,
    //    following deadline remains on the original grid.
    {
        int64_t fake_now = kAnchorNs;
        int sleep_calls = 0;
        int64_t last_sleep_ns = 0;
        int post_sleep_polls = 0;
        bool in_pace = false;
        bool entry_read = false;
        int64_t expected_deadline = kAnchorNs + kTargetNs;

        cadence::FramePacer pacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace) {
                    ++post_sleep_polls;
                    if (fake_now < expected_deadline) {
                        fake_now = std::min(fake_now + kSpinStepNs, expected_deadline);
                    }
                }
                return fake_now;
            },
            [&](int64_t ns) {
                ++sleep_calls;
                last_sleep_ns = ns;
                if (sleep_calls == 1) {
                    // Oversleep past deadline by +2 ms (18.5 + 1.5 + 2.0 = 22.0 ms).
                    fake_now += ns + kSpinMarginNs + 2'000'000LL;
                } else {
                    fake_now += ns;
                }
            });

        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
        in_pace = true;
        entry_read = false;
        pacer.Pace(); // Anchor at 1.000s, next deadline = 1.025s
        in_pace = false;

        fake_now += 5'000'000LL; // 1.005s
        post_sleep_polls = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace(); // Wakes at 1.027s; next deadline = 1.050s
        in_pace = false;

        Expect(sleep_calls == 1, "Oversleep: sleep_fn invoked once on frame 1");
        Expect(post_sleep_polls == 1, "Oversleep: zero spin-loop iterations after oversleep");
        Expect(fake_now == kAnchorNs + kTargetNs + 2'000'000LL, "Oversleep: exits at 1.027s");
        Expect(pacer.Telemetry().last_frametime_us == 27'000u, "Oversleep: frametime includes +2 ms oversleep");

        // Next frame does 5 ms work (now = 1.032s) and paces to original grid 1.050s (18 ms left).
        fake_now += 5'000'000LL;
        expected_deadline = kAnchorNs + 2 * kTargetNs;
        post_sleep_polls = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        Expect(sleep_calls == 2, "Oversleep recovery: sleeps on following frame");
        Expect(last_sleep_ns == 18'000'000LL - kSpinMarginNs, "Oversleep recovery: targets original grid (1.050s)");
        Expect(fake_now == expected_deadline, "Oversleep recovery: lands back on 1.050s");
        Expect(pacer.Telemetry().last_frametime_us == 23'000u, "Oversleep recovery: follow-up frametime is 23 ms");
    }

    // 4. Within spin margin (remaining <= 1.5 ms): sleep_fn is never invoked.
    {
        int64_t fake_now = kAnchorNs;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        int sleep_calls = 0;
        int spin_polls = 0;
        bool in_pace = false;
        bool entry_read = false;

        cadence::FramePacer pacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace) {
                    ++spin_polls;
                    if (fake_now < expected_deadline) {
                        fake_now = std::min(fake_now + kSpinStepNs, expected_deadline);
                    }
                }
                return fake_now;
            },
            [&](int64_t ns) {
                ++sleep_calls;
                fake_now += ns;
            });

        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        fake_now += 24'000'000LL; // 1.0 ms remaining <= 1.5 ms margin
        spin_polls = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;

        Expect(sleep_calls == 0, "Within spin margin: sleep_fn is skipped");
        Expect(spin_polls == 10, "Within spin margin: spins exact 1.0 ms in 10x100 us steps");
        Expect(fake_now == expected_deadline, "Within spin margin: exits at deadline");
    }
}

void TestBusyWaitBoundedness() {
    constexpr int64_t kAnchorNs = 1'000'000'000LL;
    constexpr int64_t kWorkNs = 5'000'000LL;
    constexpr int64_t kPollStepNs = 250'000LL;
    const int64_t target_ns = cadence::FramePacer::ComputeTargetIntervalNs(60u, 1u);

    int64_t fake_now = kAnchorNs;
    int sleep_calls = 0;
    int polls_this_frame = 0;
    bool in_pace = false;
    bool entry_read = false;

    cadence::FramePacer pacer(
        [&]() {
            if (in_pace && !entry_read) {
                entry_read = true;
                return fake_now;
            }
            if (in_pace) {
                ++polls_this_frame;
                fake_now += kPollStepNs;
            }
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::BusyWait);
    in_pace = true;
    entry_read = false;
    pacer.Pace(); // Anchor
    in_pace = false;

    const int64_t max_remaining_ns = target_ns - kWorkNs;
    const int max_expected_polls =
        static_cast<int>((max_remaining_ns + kPollStepNs - 1LL) / kPollStepNs) + 1;
    bool all_bounded = true;

    for (int i = 0; i < 100; ++i) {
        fake_now += kWorkNs;
        polls_this_frame = 0;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;
        if (polls_this_frame <= 0 || polls_this_frame > max_expected_polls) {
            all_bounded = false;
        }
    }

    const auto telemetry = pacer.Telemetry();
    Expect(sleep_calls == 0, "BusyWait boundedness: never invokes sleep_fn");
    Expect(all_bounded, "BusyWait boundedness: spin polls bounded by ceil(remaining/step)+1");
    Expect(telemetry.frame_count == 101u, "BusyWait boundedness: tracked 101 frames");
    Expect(
        telemetry.avg_fps_x100 >= 5950u && telemetry.avg_fps_x100 <= 6050u,
        "BusyWait boundedness: avg_fps_x100 matches ~60 FPS");
}

void TestSmallOverrunVsLargeHitchRecovery() {
    constexpr int64_t kAnchorNs = 1'000'000'000LL;
    constexpr int64_t kTargetNs = 25'000'000LL; // 40 FPS

    auto make_pacer = [](int64_t& fake_now, int& sleep_calls, int64_t& expected_deadline, bool& in_pace, bool& entry_read) {
        return cadence::FramePacer(
            [&]() {
                if (in_pace && !entry_read) {
                    entry_read = true;
                    return fake_now;
                }
                if (in_pace && fake_now < expected_deadline) {
                    fake_now = expected_deadline;
                }
                return fake_now;
            },
            [&](int64_t ns) {
                ++sleep_calls;
                fake_now += ns;
            });
    };

    // 1. Small overrun (30 ms work, +5 ms past 25 ms deadline): NO re-anchor; next fast frame catches up (20 ms).
    {
        int64_t fake_now = kAnchorNs;
        int sleep_calls = 0;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        bool in_pace = false;
        bool entry_read = false;
        auto pacer = make_pacer(fake_now, sleep_calls, expected_deadline, in_pace, entry_read);
        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);

        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Anchor 1.000s, deadline 1.025s
        fake_now += 30'000'000LL; // 1.030s
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // No re-anchor, deadline 1.050s
        Expect(sleep_calls == 0, "Small overrun: no sleep during overrun");
        Expect(pacer.Telemetry().last_frametime_us == 30'000u, "Small overrun: reports 30 ms frametime");

        fake_now += 5'000'000LL; // 1.035s
        expected_deadline = kAnchorNs + 2 * kTargetNs; // 1.050s
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
        Expect(sleep_calls == 1, "Small overrun: follow-up sleeps to original phase grid");
        Expect(fake_now == expected_deadline, "Small overrun: follow-up exits at 1.050s");
        Expect(pacer.Telemetry().last_frametime_us == 20'000u, "Small overrun: follow-up catches up in 20 ms");
    }

    // 2. Exact boundary (now == next_deadline_ns_ + target_interval_ns_, i.e. 50 ms on 25 ms target):
    //    strict '>' means NO re-anchor, so next_deadline advances to 1.050s and a fast frame at 1.055s bursts.
    {
        int64_t fake_now = kAnchorNs;
        int sleep_calls = 0;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        bool in_pace = false;
        bool entry_read = false;
        auto pacer = make_pacer(fake_now, sleep_calls, expected_deadline, in_pace, entry_read);
        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);

        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Anchor 1.000s, deadline 1.025s
        fake_now += 50'000'000LL; // 1.050s == 1.025s + 25 ms
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Strict '>' does NOT re-anchor; deadline -> 1.050s
        Expect(sleep_calls == 0, "Exact 2x boundary: no sleep");

        fake_now += 5'000'000LL; // 1.055s > 1.050s -> still skips wait (single catch-up frame)
        expected_deadline = 1'050'000'000LL;
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
        Expect(sleep_calls == 0, "Exact 2x boundary: strict '>' does not re-anchor so follow-up frame does not wait");
        Expect(pacer.Telemetry().last_frametime_us == 5'000u, "Exact 2x boundary: follow-up completes in 5 ms");
    }

    // 3. Large hitch (80 ms > 50 ms): re-anchors cleanly so follow-up fast frame waits full remaining 20 ms.
    {
        int64_t fake_now = kAnchorNs;
        int sleep_calls = 0;
        int64_t expected_deadline = kAnchorNs + kTargetNs;
        bool in_pace = false;
        bool entry_read = false;
        auto pacer = make_pacer(fake_now, sleep_calls, expected_deadline, in_pace, entry_read);
        pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);

        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Anchor 1.000s, deadline 1.025s
        fake_now += 80'000'000LL; // 1.080s > 1.050s
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Re-anchors -> deadline 1.105s
        Expect(sleep_calls == 0, "Large hitch: no sleep during hitch");
        Expect(pacer.Telemetry().hitch_count == 1u, "Large hitch: increments hitch_count");

        fake_now += 5'000'000LL; // 1.085s
        expected_deadline = kAnchorNs + 80'000'000LL + kTargetNs; // 1.105s
        in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
        Expect(sleep_calls == 1, "Large hitch: follow-up sleeps instead of bursting");
        Expect(fake_now == expected_deadline, "Large hitch: follow-up exits at 1.105s");
        Expect(pacer.Telemetry().last_frametime_us == 25'000u, "Large hitch: follow-up is a full 25 ms interval");
    }
}

void TestActiveSessionTransitionsAndReconfigure() {
    int64_t fake_now = 1'000'000'000LL;
    int sleep_calls = 0;
    int64_t expected_deadline = 0;
    bool in_pace = false;
    bool entry_read = false;

    cadence::FramePacer pacer(
        [&]() {
            if (in_pace && !entry_read) {
                entry_read = true;
                return fake_now;
            }
            if (in_pace && expected_deadline > 0 && fake_now < expected_deadline) {
                fake_now = expected_deadline;
            }
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    auto pace_once = [&](int64_t work_ns, int64_t deadline) {
        fake_now += work_ns;
        expected_deadline = deadline;
        in_pace = true;
        entry_read = false;
        pacer.Pace();
        in_pace = false;
    };

    const int64_t iv60 = cadence::FramePacer::ComputeTargetIntervalNs(60u, 1u);
    const int64_t iv40 = cadence::FramePacer::ComputeTargetIntervalNs(40u, 1u);
    const int64_t iv45 = cadence::FramePacer::ComputeTargetIntervalNs(45u, 1u);

    // 1. Mid-session FPS changes: 60 -> 40 -> 45 -> uncapped -> 60
    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::HybridWait);
    pace_once(0, 0);
    const int64_t d1 = fake_now + iv60;
    pace_once(5'000'000LL, d1);
    Expect(fake_now == d1, "Transition start: 60 FPS frame paced");

    // Switch to 40 FPS: first frame resets anchor (no sleep on stale deadline); second frame paces at 25 ms.
    sleep_calls = 0;
    pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
    const int64_t anchor40 = fake_now + 2'000'000LL;
    pace_once(2'000'000LL, 0);
    Expect(sleep_calls == 0, "Transition 60->40: first frame re-anchors with no stale sleep");
    pace_once(5'000'000LL, anchor40 + iv40);
    Expect(sleep_calls == 1 && fake_now == anchor40 + iv40, "Transition 60->40: second frame paces at 25 ms");

    // Switch to 45 FPS.
    sleep_calls = 0;
    pacer.Configure(45u, 1u, cadence::ipc::PacingMode::HybridWait);
    const int64_t anchor45 = fake_now + 2'000'000LL;
    pace_once(2'000'000LL, 0);
    Expect(sleep_calls == 0, "Transition 40->45: first frame re-anchors with no stale sleep");
    pace_once(5'000'000LL, anchor45 + iv45);
    Expect(sleep_calls == 1 && fake_now == anchor45 + iv45, "Transition 40->45: second frame paces at 22.222 ms");

    // Switch to uncapped (0/1).
    sleep_calls = 0;
    pacer.Configure(0u, 1u, cadence::ipc::PacingMode::HybridWait);
    pace_once(3'000'000LL, 0);
    pace_once(3'000'000LL, 0);
    Expect(sleep_calls == 0, "Transition 45->uncapped: never sleeps");

    // Switch back to 60 FPS.
    sleep_calls = 0;
    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::HybridWait);
    const int64_t anchor60 = fake_now + 2'000'000LL;
    pace_once(2'000'000LL, 0);
    Expect(sleep_calls == 0, "Transition uncapped->60: first frame re-anchors with no sleep");
    pace_once(5'000'000LL, anchor60 + iv60);
    Expect(sleep_calls == 1 && fake_now == anchor60 + iv60, "Transition uncapped->60: second frame paces at 16.667 ms");

    const uint64_t count_after_fps = pacer.Telemetry().frame_count;
    Expect(count_after_fps == 10u, "FPS transitions keep frame_count continuous");

    // 2. No-op Configure() with identical parameters does NOT reset next_deadline_ns_.
    sleep_calls = 0;
    const int64_t existing_deadline = fake_now + iv60;
    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::HybridWait);
    pace_once(5'000'000LL, existing_deadline);
    Expect(sleep_calls == 1 && fake_now == existing_deadline, "No-op Configure preserves existing deadline");

    // 3. Mode switch: HybridWait -> BusyWait -> HybridWait.
    sleep_calls = 0;
    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::BusyWait);
    const int64_t busy_anchor = fake_now + 2'000'000LL;
    pace_once(2'000'000LL, 0); // Re-anchor after mode change
    pace_once(5'000'000LL, busy_anchor + iv60);
    Expect(sleep_calls == 0 && fake_now == busy_anchor + iv60, "BusyWait after mode switch never sleeps");

    sleep_calls = 0;
    pacer.Configure(60u, 1u, cadence::ipc::PacingMode::HybridWait);
    const int64_t hybrid_anchor = fake_now + 2'000'000LL;
    pace_once(2'000'000LL, 0); // Re-anchor after mode change
    pace_once(5'000'000LL, hybrid_anchor + iv60);
    Expect(sleep_calls == 1 && fake_now == hybrid_anchor + iv60, "HybridWait after mode switch resumes sleeping");
}

void TestResetAndFirstFrameSemantics() {
    int64_t fake_now = 1'000'000'000LL;
    int sleep_calls = 0;
    int64_t expected_deadline = 0;
    bool in_pace = false;
    bool entry_read = false;

    cadence::FramePacer pacer(
        [&]() {
            if (in_pace && !entry_read) {
                entry_read = true;
                return fake_now;
            }
            if (in_pace && expected_deadline > 0 && fake_now < expected_deadline) {
                fake_now = expected_deadline;
            }
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);

    // Dirty state before reset.
    in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
    fake_now += 5'000'000LL;
    expected_deadline = 1'025'000'000LL;
    in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;

    pacer.Reset();
    sleep_calls = 0;
    fake_now = 5'000'000'000LL;

    // First frame after Reset().
    in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
    auto t1 = pacer.Telemetry();
    Expect(sleep_calls == 0, "First frame after Reset: no sleep");
    Expect(t1.frame_count == 1u, "First frame after Reset: frame_count == 1");
    Expect(t1.last_frametime_us == 0u, "First frame after Reset: last_frametime_us == 0");
    Expect(t1.last_work_time_us == 0u, "First frame after Reset: last_work_time_us == 0");
    Expect(t1.p99_frametime_us == 0u, "First frame after Reset: p99_frametime_us == 0");
    Expect(t1.avg_fps_x100 == 0u, "First frame after Reset: avg_fps_x100 == 0");

    // Second frame after 5 ms work at 40 FPS.
    fake_now += 5'000'000LL;
    expected_deadline = 5'025'000'000LL;
    in_pace = true; entry_read = false; pacer.Pace(); in_pace = false;
    auto t2 = pacer.Telemetry();
    Expect(sleep_calls == 1, "Second frame after Reset: paces via sleep");
    Expect(t2.frame_count == 2u, "Second frame after Reset: frame_count == 2");
    Expect(t2.last_frametime_us == 25'000u, "Second frame after Reset: last_frametime_us == 25000");
    Expect(t2.last_work_time_us == 5'000u, "Second frame after Reset: last_work_time_us == 5000");
    Expect(t2.p99_frametime_us == 25'000u, "Second frame after Reset: p99_frametime_us == 25000");
    Expect(t2.avg_fps_x100 == 4000u, "Second frame after Reset: avg_fps_x100 == 4000");
}

void TestTelemetrySemanticsAndScanoutSourceSwitch() {
    int64_t fake_now = 1'000'000'000LL;
    int64_t expected_deadline = 0;
    bool in_pace = false;
    bool entry_read = false;

    cadence::FramePacer pacer(
        [&]() {
            if (in_pace && !entry_read) {
                entry_read = true;
                return fake_now;
            }
            if (in_pace && expected_deadline > 0 && fake_now < expected_deadline) {
                fake_now = expected_deadline;
            }
            return fake_now;
        },
        [&](int64_t ns) { fake_now += ns; });

    pacer.Configure(40u, 1u, cadence::ipc::PacingMode::HybridWait);
    in_pace = true; entry_read = false; pacer.Pace(); in_pace = false; // Anchor at 1.000s

    // 1. Pre-Pace GPU wait wall time is included in last_work_time_us;
    //    post-Present wait excluded via MarkFrameWorkStart(); frametime stays boundary-to-boundary.
    fake_now += 8'000'000LL; // 8 ms post-Present wait
    pacer.MarkFrameWorkStart();
    fake_now += 6'000'000LL + 4'000'000LL; // 6 ms CPU + 4 ms pre-Pace GPU wait = 10 ms work
    pacer.SetGpuExecutionSample(3'200u, cadence::ipc::GpuExecStatusCode::Available);
    expected_deadline = 1'025'000'000LL;
    in_pace = true; entry_read = false; pacer.Pace(4'000u, false); in_pace = false;

    auto t = pacer.Telemetry();
    Expect(t.last_work_time_us == 10'000u, "Work time includes pre-Pace GPU wait and excludes post-Present wait");
    Expect(t.last_frametime_us == 25'000u, "Frametime measures pacing-boundary-to-pacing-boundary (25 ms)");
    Expect(t.gpu_wait_time_us == 4'000u, "gpu_wait_time_us tracks Pace(gpu_wait_us)");
    Expect(t.gpu_exec_time_us == 3'200u, "gpu_exec_time_us stays strictly separate from gpu_wait_time_us");
    Expect(
        t.gpu_exec_status == static_cast<uint32_t>(cadence::ipc::GpuExecStatusCode::Available),
        "gpu_exec_status reports Available");

    // Changing GPU exec sample to Unavailable clears gpu_exec_time_us without disturbing gpu_wait_time_us.
    pacer.SetGpuExecutionSample(9'999u, cadence::ipc::GpuExecStatusCode::Unavailable);
    t = pacer.Telemetry();
    Expect(t.gpu_exec_time_us == 0u, "Unavailable status zeroes gpu_exec_time_us");
    Expect(t.gpu_wait_time_us == 4'000u, "gpu_wait_time_us unaffected by GPU exec status");

    // 2. Scanout source-switch resets rolling scanout window (PR C1 fix).
    pacer.RecordScanoutSample(100'000'000LL, 1u, true);  // hardware anchor
    pacer.RecordScanoutSample(125'000'000LL, 4u, true);  // +25 ms
    pacer.RecordScanoutSample(152'000'000LL, 7u, true);  // +27 ms
    t = pacer.Telemetry();
    Expect(t.avg_scanout_interval_us == 26'000u, "Hardware scanout avg is 26 ms");
    Expect(t.scanout_jitter_us == 1'000u, "Hardware scanout MAD jitter is 1 ms");
    Expect(
        (t.present_diag_flags & cadence::ipc::PresentDiagScanoutHardwareStats) != 0u,
        "Hardware scanout flag set");

    // Switch to QPC fallback: window must clear immediately.
    pacer.RecordScanoutSample(200'000'000LL, 0u, false);
    t = pacer.Telemetry();
    Expect(t.avg_scanout_interval_us == 0u, "Source switch HW->fallback resets avg_scanout_interval_us");
    Expect(t.scanout_jitter_us == 0u, "Source switch HW->fallback resets scanout_jitter_us");
    Expect(
        (t.present_diag_flags & cadence::ipc::PresentDiagScanoutHardwareStats) == 0u,
        "Source switch HW->fallback clears hardware scanout flag");

    // Second fallback sample (+16.667 ms) must not blend with prior 25/27 ms hardware samples.
    pacer.RecordScanoutSample(216'667'000LL, 0u, false);
    t = pacer.Telemetry();
    Expect(t.avg_scanout_interval_us == 16'667u, "Fallback avg reflects only fallback interval (16.667 ms)");
    Expect(t.scanout_jitter_us == 0u, "Single fallback interval has 0 jitter");

    // Switch back to hardware: window must clear again.
    pacer.RecordScanoutSample(300'000'000LL, 10u, true);
    t = pacer.Telemetry();
    Expect(t.avg_scanout_interval_us == 0u, "Source switch fallback->HW resets avg_scanout_interval_us");
    Expect(
        (t.present_diag_flags & cadence::ipc::PresentDiagScanoutHardwareStats) != 0u,
        "Source switch fallback->HW sets hardware scanout flag");

    pacer.RecordScanoutSample(325'000'000LL, 13u, true);
    t = pacer.Telemetry();
    Expect(t.avg_scanout_interval_us == 25'000u, "Hardware avg after switch back is 25 ms");
}

void TestFrameGenIsolation() {
    int64_t fake_now = 1'000'000'000LL;
    int sleep_calls = 0;
    int64_t expected_deadline = 0;
    bool in_pace = false;
    bool entry_read = false;

    cadence::FramePacer pacer(
        [&]() {
            if (in_pace && !entry_read) {
                entry_read = true;
                return fake_now;
            }
            if (in_pace && expected_deadline > 0 && fake_now < expected_deadline) {
                fake_now = expected_deadline;
            }
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    const int64_t target_ns = cadence::FramePacer::ComputeTargetIntervalNs(30u, 1u); // 33,333,333 ns
    pacer.Configure(30u, 1u, cadence::ipc::PacingMode::HybridWait);
    pacer.SetFrameGenAware(true);

    // Anchor base frame.
    in_pace = true; entry_read = false; pacer.Pace(0u, false); in_pace = false;
    const int64_t anchor_ns = fake_now;

    // Verify ShouldSkipForFrameGen threshold (35% of 33.333 ms = 11.666 ms).
    Expect(
        pacer.ShouldSkipForFrameGen(anchor_ns + 11'000'000LL),
        "ShouldSkipForFrameGen true below 35% of base interval");
    Expect(
        !pacer.ShouldSkipForFrameGen(anchor_ns + 12'000'000LL),
        "ShouldSkipForFrameGen false at/above 35% of base interval");

    pacer.SetFrameGenAware(false);
    Expect(
        !pacer.ShouldSkipForFrameGen(anchor_ns + 1'000'000LL),
        "ShouldSkipForFrameGen false when disabled");
    pacer.SetFrameGenAware(true);

    int fg_sleep_calls = 0;
    for (int i = 1; i <= 16; ++i) {
        // Interpolated frame arrives +16.667 ms after base frame with bogus huge gpu_wait_us.
        fake_now = anchor_ns + (i - 1) * target_ns + 16'667'000LL;
        const int before_fg = sleep_calls;
        in_pace = true; entry_read = false; pacer.Pace(99'999u, true); in_pace = false;
        fg_sleep_calls += (sleep_calls - before_fg);

        // Next base frame starts work after the interpolated frame, takes 10 ms CPU/GPU work, and waits 4 ms on GPU.
        pacer.MarkFrameWorkStart();
        fake_now += 10'000'000LL;
        expected_deadline = anchor_ns + i * target_ns;
        in_pace = true; entry_read = false; pacer.Pace(4'000u, false); in_pace = false;
    }

    const auto t = pacer.Telemetry();
    Expect(fg_sleep_calls == 0, "FG interpolated frames never invoke sleep_fn");
    Expect(t.avg_work_time_us == 10'000u, "FG interpolated frames do not affect avg_work_time_us");
    Expect(t.gpu_wait_time_us == 4'000u, "FG interpolated frames do not affect gpu_wait_time_us");
    Expect(
        t.p99_frametime_us >= 33'330u && t.p99_frametime_us <= 33'340u,
        "FG interpolated frames do not pollute base p99_frametime_us");
    Expect(t.budget_overrun_count == 0u, "FG interpolated frames do not increment budget_overrun_count");
    Expect(t.hitch_count == 0u, "FG interpolated frames do not increment hitch_count");
    Expect(
        t.avg_fps_x100 >= 5950u && t.avg_fps_x100 <= 6050u,
        "Output avg_fps_x100 reflects ~60 FPS combined FG cadence");
    Expect(
        t.one_percent_low_x100 >= 2990u && t.one_percent_low_x100 <= 3010u,
        "1% low reflects 30 FPS base-frame cadence");
}

} // namespace

int main() {
    TestLongRunDeadlineStabilityAndZeroDrift();
    TestHybridWaitSleepAccuracy();
    TestBusyWaitBoundedness();
    TestSmallOverrunVsLargeHitchRecovery();
    TestActiveSessionTransitionsAndReconfigure();
    TestResetAndFirstFrameSemantics();
    TestTelemetrySemanticsAndScanoutSourceSwitch();
    TestFrameGenIsolation();

    if (g_failures == 0) {
        std::cout << "All Cadence frame pacing audit tests passed!\n";
        return 0;
    }
    return 1;
}
