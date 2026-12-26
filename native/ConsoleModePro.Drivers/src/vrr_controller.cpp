#include "consolemode/vrr_controller.h"

namespace consolemode::vrr {

VrrController::VrrController(std::vector<std::unique_ptr<IVrrBackend>> backends)
    : backends_(std::move(backends)), backend_initialized_(backends_.size(), false) {}

VrrController::~VrrController() {
    Shutdown();
}

bool VrrController::Initialize() {
    if (initialized_) {
        return active_backend_ != nullptr;
    }

    IVrrBackend* first_initialized = nullptr;
    IVrrBackend* first_supported = nullptr;

    for (size_t i = 0; i < backends_.size(); ++i) {
        if (!backends_[i]) {
            continue;
        }

        if (backends_[i]->Initialize()) {
            backend_initialized_[i] = true;
            if (first_initialized == nullptr) {
                first_initialized = backends_[i].get();
            }
            if (first_supported == nullptr && backends_[i]->IsSupported()) {
                first_supported = backends_[i].get();
            }
        }
    }

    active_backend_ = (first_supported != nullptr) ? first_supported : first_initialized;
    initialized_ = (active_backend_ != nullptr);
    return initialized_;
}

void VrrController::Shutdown() {
    for (size_t i = 0; i < backends_.size(); ++i) {
        if (backend_initialized_[i] && backends_[i]) {
            backends_[i]->Shutdown();
            backend_initialized_[i] = false;
        }
    }
    active_backend_ = nullptr;
    initialized_ = false;
}

GpuVendor VrrController::Vendor() const {
    return (!initialized_ || active_backend_ == nullptr) ? GpuVendor::None : active_backend_->Vendor();
}

bool VrrController::IsSupported() const {
    return initialized_ && active_backend_ != nullptr && active_backend_->IsSupported();
}

bool VrrController::IsEnabled() const {
    return IsSupported() && active_backend_->IsEnabled();
}

VrrStatus VrrController::QueryStatus() const {
    VrrStatus status{};
    if (!initialized_ || active_backend_ == nullptr) {
        return status;
    }

    status.vendor = active_backend_->Vendor();
    status.driver_available = true;
    status.supported = active_backend_->IsSupported();
    status.enabled = status.supported ? active_backend_->IsEnabled() : false;
    return status;
}

bool VrrController::SetEnabled(bool enabled) {
    if (!initialized_ || active_backend_ == nullptr || !active_backend_->IsSupported()) {
        return false;
    }

    return active_backend_->SetEnabled(enabled);
}

} // namespace consolemode::vrr
