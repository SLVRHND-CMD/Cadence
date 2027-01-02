#include "cadence/present_arbiter.h"

namespace cadence::arbiter {

PresentArbiter::PresentArbiter(uint64_t interop_suppress_window_ms)
    : interop_suppress_window_ms_(interop_suppress_window_ms) {
}

bool PresentArbiter::CanProcessPresent(ipc::GraphicsApi api, uint64_t now_ms, int nested_depth) const {
    if (nested_depth > 0) {
        return false;
    }

    std::lock_guard<std::mutex> lock(mutex_);

    if (api == ipc::GraphicsApi::Vulkan || api == ipc::GraphicsApi::OpenGL) {
        return true;
    }

    if (last_non_dxgi_api_ != ipc::GraphicsApi::Unknown &&
        now_ms >= last_non_dxgi_ms_ &&
        (now_ms - last_non_dxgi_ms_) < interop_suppress_window_ms_) {
        return false;
    }

    return true;
}

bool PresentArbiter::ShouldProcessPresent(ipc::GraphicsApi api, uint64_t now_ms, int nested_depth) {
    if (nested_depth > 0) {
        return false;
    }

    std::lock_guard<std::mutex> lock(mutex_);

    if (api == ipc::GraphicsApi::Vulkan || api == ipc::GraphicsApi::OpenGL) {
        last_non_dxgi_api_ = api;
        last_non_dxgi_ms_ = now_ms;
        active_api_ = api;
        return true;
    }

    if (last_non_dxgi_api_ != ipc::GraphicsApi::Unknown &&
        now_ms >= last_non_dxgi_ms_ &&
        (now_ms - last_non_dxgi_ms_) < interop_suppress_window_ms_) {
        return false;
    }

    last_non_dxgi_api_ = ipc::GraphicsApi::Unknown;
    active_api_ = api;
    return true;
}

ipc::GraphicsApi PresentArbiter::ActiveApi() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return active_api_;
}

void PresentArbiter::Reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    active_api_ = ipc::GraphicsApi::Unknown;
    last_non_dxgi_api_ = ipc::GraphicsApi::Unknown;
    last_non_dxgi_ms_ = 0;
}

} // namespace cadence::arbiter
