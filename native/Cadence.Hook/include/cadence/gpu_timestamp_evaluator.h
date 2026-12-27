#pragma once

#include "cadence/ipc_protocol.h"

#include <cstdint>

namespace cadence::gpu_timing {

inline constexpr uint64_t kMaxValidGpuFrameUs = 2'000'000ULL; // 2 s sanity cap

struct TimestampEvalResult {
    uint32_t duration_us = 0;
    ipc::GpuExecStatusCode status = ipc::GpuExecStatusCode::NotInstrumented;
};

[[nodiscard]] constexpr TimestampEvalResult EvaluateTimestampTicks(
    uint64_t start_tick,
    uint64_t end_tick,
    uint64_t frequency_hz,
    bool disjoint) noexcept {
    if (disjoint) {
        return TimestampEvalResult{0u, ipc::GpuExecStatusCode::Disjoint};
    }

    if (frequency_hz == 0ULL || end_tick <= start_tick) {
        return TimestampEvalResult{0u, ipc::GpuExecStatusCode::InvalidSample};
    }

    const uint64_t delta = end_tick - start_tick;
    const uint64_t seconds = delta / frequency_hz;
    if (seconds > (kMaxValidGpuFrameUs / 1'000'000ULL)) {
        return TimestampEvalResult{0u, ipc::GpuExecStatusCode::InvalidSample};
    }

    const uint64_t remainder = delta % frequency_hz;
    const uint64_t us = seconds * 1'000'000ULL + (remainder * 1'000'000ULL) / frequency_hz;
    if (us == 0ULL || us > kMaxValidGpuFrameUs) {
        return TimestampEvalResult{0u, ipc::GpuExecStatusCode::InvalidSample};
    }

    return TimestampEvalResult{static_cast<uint32_t>(us), ipc::GpuExecStatusCode::Available};
}

} // namespace cadence::gpu_timing
