#pragma once

#include <cstdint>
#include <memory>
#include <vector>

namespace consolemode::vrr {

enum class GpuVendor : uint32_t {
    None = 0,
    Nvidia = 1,
    Amd = 2,
    Intel = 3,
};

struct VrrStatus {
    GpuVendor vendor = GpuVendor::None;
    bool driver_available = false;
    bool supported = false;
    bool enabled = false;
};

class IVrrBackend {
public:
    virtual ~IVrrBackend() = default;

    virtual GpuVendor Vendor() const = 0;
    virtual bool Initialize() = 0;
    virtual void Shutdown() = 0;
    virtual bool IsSupported() const = 0;
    virtual bool IsEnabled() const = 0;
    virtual bool SetEnabled(bool enabled) = 0;
};

class VrrController {
public:
    explicit VrrController(std::vector<std::unique_ptr<IVrrBackend>> backends);
    ~VrrController();

    VrrController(const VrrController&) = delete;
    VrrController& operator=(const VrrController&) = delete;

    bool Initialize();
    void Shutdown();

    GpuVendor Vendor() const;
    bool IsSupported() const;
    bool IsEnabled() const;
    VrrStatus QueryStatus() const;
    bool SetEnabled(bool enabled);

private:
    std::vector<std::unique_ptr<IVrrBackend>> backends_;
    std::vector<bool> backend_initialized_;
    IVrrBackend* active_backend_ = nullptr;
    bool initialized_ = false;
};

} // namespace consolemode::vrr
