#include "nvapi_vrr_backend.h"

#include <windows.h>
#include <nvapi.h>

#include <cstring>

namespace consolemode::vrr {

NvapiVrrBackend::~NvapiVrrBackend() {
    Shutdown();
}

bool NvapiVrrBackend::Initialize() {
    if (initialized_) {
        return true;
    }

    if (NvAPI_Initialize() != NVAPI_OK) {
        return false;
    }

    initialized_ = true;
    has_display_id_ = ResolvePrimaryDisplayId();
    return true;
}

void NvapiVrrBackend::Shutdown() {
    if (initialized_) {
        NvAPI_Unload();
        initialized_ = false;
        has_display_id_ = false;
        display_id_ = 0;
    }
}

bool NvapiVrrBackend::ResolvePrimaryDisplayId() const {
    has_display_id_ = false;
    display_id_ = 0;

    DISPLAY_DEVICEA dev{};
    dev.cb = sizeof(dev);
    for (DWORD i = 0; EnumDisplayDevicesA(nullptr, i, &dev, 0); ++i) {
        if ((dev.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0 &&
            (dev.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0) {
            NvU32 id = 0;
            if (NvAPI_DISP_GetDisplayIdByDisplayName(dev.DeviceName, &id) == NVAPI_OK) {
                display_id_ = id;
                has_display_id_ = true;
                return true;
            }
            // Primary display is driven by another GPU (e.g., AMD/Intel iGPU on Optimus laptop).
            // Do not fall back to a secondary NVIDIA display.
            return false;
        }
        std::memset(&dev, 0, sizeof(dev));
        dev.cb = sizeof(dev);
    }

    return false;
}

bool NvapiVrrBackend::TryQueryAdaptiveSync(bool& out_enabled) const {
    if (!initialized_ || !ResolvePrimaryDisplayId()) {
        return false;
    }

    NV_GET_ADAPTIVE_SYNC_DATA data{};
    data.version = NV_GET_ADAPTIVE_SYNC_DATA_VER;
    if (NvAPI_DISP_GetAdaptiveSyncData(display_id_, &data) != NVAPI_OK) {
        return false;
    }

    out_enabled = (data.bDisableAdaptiveSync == 0);
    return true;
}

bool NvapiVrrBackend::TrySetAdaptiveSync(bool enabled) {
    if (!initialized_ || !ResolvePrimaryDisplayId()) {
        return false;
    }

    NV_SET_ADAPTIVE_SYNC_DATA data{};
    data.version = NV_SET_ADAPTIVE_SYNC_DATA_VER;
    data.bDisableAdaptiveSync = enabled ? 0u : 1u;
    data.maxFrameIntervalNs = 0;
    return NvAPI_DISP_SetAdaptiveSyncData(display_id_, &data) == NVAPI_OK;
}

bool NvapiVrrBackend::IsSupported() const {
    if (!initialized_) {
        return false;
    }

    // Require hardware Adaptive Sync / G-Sync support on the Windows primary display
    // rather than falling back to the software DRS profile (which returns true even on non-VRR monitors
    // or Optimus laptops where the primary panel is driven by AMD/Intel iGPU).
    bool dummy = false;
    return TryQueryAdaptiveSync(dummy);
}

bool NvapiVrrBackend::IsEnabled() const {
    if (!initialized_) {
        return false;
    }

    bool enabled = false;
    if (TryQueryAdaptiveSync(enabled)) {
        return enabled;
    }
    return false;
}

bool NvapiVrrBackend::SetEnabled(bool enabled) {
    if (!initialized_) {
        return false;
    }

    return TrySetAdaptiveSync(enabled);
}

} // namespace consolemode::vrr
