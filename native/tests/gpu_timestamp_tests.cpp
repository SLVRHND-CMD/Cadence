#include "cadence/gpu_timestamp_evaluator.h"

#include <cstdint>
#include <iostream>
#include <limits>

namespace {

using cadence::gpu_timing::EvaluateTimestampTicks;
using cadence::gpu_timing::TimestampEvalResult;
using cadence::ipc::GpuExecStatusCode;

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

void TestValidClockConversions() {
    // 1 GHz clock: 18,500,000 ticks = 18,500 us (18.5 ms)
    const TimestampEvalResult r1 = EvaluateTimestampTicks(1000ULL, 18'501'000ULL, 1'000'000'000ULL, false);
    Expect(r1.status == GpuExecStatusCode::Available && r1.duration_us == 18'500u,
           "1 GHz clock converts accurately to 18500 us");

    // 27 MHz clock: 675,000 ticks = 25,000 us (25.0 ms)
    const TimestampEvalResult r2 = EvaluateTimestampTicks(0ULL, 675'000ULL, 27'000'000ULL, false);
    Expect(r2.status == GpuExecStatusCode::Available && r2.duration_us == 25'000u,
           "27 MHz clock converts accurately to 25000 us");

    // 10 MHz clock: 166,670 ticks = 16,667 us
    const TimestampEvalResult r3 = EvaluateTimestampTicks(500'000ULL, 666'670ULL, 10'000'000ULL, false);
    Expect(r3.status == GpuExecStatusCode::Available && r3.duration_us == 16'667u,
           "10 MHz clock converts accurately to 16667 us");
}

void TestDisjointAndInvalidSamples() {
    const TimestampEvalResult dis = EvaluateTimestampTicks(100ULL, 200'000ULL, 1'000'000ULL, true);
    Expect(dis.status == GpuExecStatusCode::Disjoint && dis.duration_us == 0u,
           "Disjoint query returns Disjoint and 0 us");

    const TimestampEvalResult zf = EvaluateTimestampTicks(100ULL, 200'000ULL, 0ULL, false);
    Expect(zf.status == GpuExecStatusCode::InvalidSample && zf.duration_us == 0u,
           "Zero frequency returns InvalidSample");

    const TimestampEvalResult eq = EvaluateTimestampTicks(500ULL, 500ULL, 1'000'000ULL, false);
    Expect(eq.status == GpuExecStatusCode::InvalidSample && eq.duration_us == 0u,
           "Equal start/end ticks return InvalidSample");

    const TimestampEvalResult back = EvaluateTimestampTicks(900ULL, 500ULL, 1'000'000ULL, false);
    Expect(back.status == GpuExecStatusCode::InvalidSample && back.duration_us == 0u,
           "Backwards tick delta returns InvalidSample");

    const TimestampEvalResult zero_us = EvaluateTimestampTicks(1000ULL, 1001ULL, 1'000'000'000ULL, false);
    Expect(zero_us.status == GpuExecStatusCode::InvalidSample && zero_us.duration_us == 0u,
           "Sub-microsecond rounding to 0 returns InvalidSample");
}

void TestOutlierAndOverflowSafety() {
    // 3 seconds > 2 second cap
    const TimestampEvalResult huge = EvaluateTimestampTicks(0ULL, 3'000'000ULL, 1'000'000ULL, false);
    Expect(huge.status == GpuExecStatusCode::InvalidSample && huge.duration_us == 0u,
           "Duration > 2 s rejected as InvalidSample");

    // Near UINT64_MAX ticks with small valid delta (10 ms at 1 GHz)
    constexpr uint64_t kFreq = 1'000'000'000ULL;
    constexpr uint64_t kEnd = std::numeric_limits<uint64_t>::max() - 10ULL;
    constexpr uint64_t kStart = kEnd - 10'000'000ULL;
    const TimestampEvalResult high = EvaluateTimestampTicks(kStart, kEnd, kFreq, false);
    Expect(high.status == GpuExecStatusCode::Available && high.duration_us == 10'000u,
           "High-magnitude ticks convert without overflow");

    // Near UINT64_MAX delta should cleanly return InvalidSample without wrapping
    const TimestampEvalResult max_delta = EvaluateTimestampTicks(0ULL, std::numeric_limits<uint64_t>::max(), 1'000'000ULL, false);
    Expect(max_delta.status == GpuExecStatusCode::InvalidSample && max_delta.duration_us == 0u,
           "Max uint64 delta cleanly rejected without overflow");
}

} // namespace

int main() {
    TestValidClockConversions();
    TestDisjointAndInvalidSamples();
    TestOutlierAndOverflowSafety();

    if (g_failures > 0) {
        std::cerr << g_failures << " test assertion(s) failed.\n";
        return 1;
    }

    std::cout << "All gpu_timestamp_tests passed.\n";
    return 0;
}
