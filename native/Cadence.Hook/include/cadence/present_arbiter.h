#pragma once

#include "cadence/ipc_protocol.h"

#include <cstdint>
#include <mutex>

namespace cadence::arbiter {

// Arbitrates which graphics API owns frame pacing in the current process and suppresses
// duplicate pacing from nested hooks (Present1 -> Present, vulkan-1 -> ICD) or DXGI interop.
class PresentArbiter {
public:
    static constexpr uint64_t kDefaultInteropSuppressWindowMs = 2000u;

    explicit PresentArbiter(uint64_t interop_suppress_window_ms = kDefaultInteropSuppressWindowMs);

    bool CanProcessPresent(ipc::GraphicsApi api, uint64_t now_ms, int nested_depth) const;
    bool ShouldProcessPresent(ipc::GraphicsApi api, uint64_t now_ms, int nested_depth);
    ipc::GraphicsApi ActiveApi() const;
    void Reset();

private:
    uint64_t interop_suppress_window_ms_;
    mutable std::mutex mutex_;
    ipc::GraphicsApi active_api_ = ipc::GraphicsApi::Unknown;
    ipc::GraphicsApi last_non_dxgi_api_ = ipc::GraphicsApi::Unknown;
    uint64_t last_non_dxgi_ms_ = 0;
};

} // namespace cadence::arbiter
