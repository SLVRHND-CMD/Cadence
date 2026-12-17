#include "nvapi_vrr_backend.h"

#include <windows.h>
#include <nvapi.h>
#include <NvApiDriverSettings.h>

#include <cstring>

namespace consolemode::vrr {

namespace {

struct DrsSessionGuard {
    NvDRSSessionHandle handle = nullptr;

    ~DrsSessionGuard() {
        if (handle != nullptr) {
            NvAPI_DRS_DestroySession(handle);
            handle = nullptr;
        }
    }
};

} // namespace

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
        has_saved_drs_vrr_mode_ = false;
        saved_drs_vrr_mode_ = 0;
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

bool NvapiVrrBackend::TryQueryDrsVrrMode(bool& out_enabled) const {
    if (!initialized_ || !has_display_id_) {
        return false;
    }

    DrsSessionGuard session;
    if (NvAPI_DRS_CreateSession(&session.handle) != NVAPI_OK || session.handle == nullptr) {
        return false;
    }
    if (NvAPI_DRS_LoadSettings(session.handle) != NVAPI_OK) {
        return false;
    }

    NvDRSProfileHandle base_profile = nullptr;
    if (NvAPI_DRS_GetBaseProfile(session.handle, &base_profile) != NVAPI_OK || base_profile == nullptr) {
        return false;
    }

    NVDRS_SETTING setting{};
    setting.version = NVDRS_SETTING_VER;
    const NvAPI_Status st = NvAPI_DRS_GetSetting(session.handle, base_profile, VRR_MODE_ID, &setting);
    if (st == NVAPI_OK) {
        out_enabled = (setting.u32CurrentValue != VRR_MODE_DISABLED);
        return true;
    }
    if (st == NVAPI_SETTING_NOT_FOUND) {
        out_enabled = true; // Driver default is VRR_MODE_DEFAULT (fullscreen enabled)
        return true;
    }

    return false;
}

bool NvapiVrrBackend::TrySetDrsVrrMode(bool enabled) {
    if (!initialized_ || !has_display_id_) {
        return false;
    }

    DrsSessionGuard session;
    if (NvAPI_DRS_CreateSession(&session.handle) != NVAPI_OK || session.handle == nullptr) {
        return false;
    }
    if (NvAPI_DRS_LoadSettings(session.handle) != NVAPI_OK) {
        return false;
    }

    NvDRSProfileHandle base_profile = nullptr;
    if (NvAPI_DRS_GetBaseProfile(session.handle, &base_profile) != NVAPI_OK || base_profile == nullptr) {
        return false;
    }

    if (!has_saved_drs_vrr_mode_) {
        NVDRS_SETTING existing{};
        existing.version = NVDRS_SETTING_VER;
        if (NvAPI_DRS_GetSetting(session.handle, base_profile, VRR_MODE_ID, &existing) == NVAPI_OK &&
            existing.u32CurrentValue != VRR_MODE_DISABLED) {
            saved_drs_vrr_mode_ = existing.u32CurrentValue;
            has_saved_drs_vrr_mode_ = true;
        }
    }

    NVDRS_SETTING setting{};
    setting.version = NVDRS_SETTING_VER;
    setting.settingId = VRR_MODE_ID;
    setting.settingType = NVDRS_DWORD_TYPE;
    setting.u32CurrentValue = enabled
        ? (has_saved_drs_vrr_mode_ ? saved_drs_vrr_mode_ : VRR_MODE_FULLSCREEN_ONLY)
        : VRR_MODE_DISABLED;

    if (NvAPI_DRS_SetSetting(session.handle, base_profile, &setting) != NVAPI_OK) {
        return false;
    }

    return NvAPI_DRS_SaveSettings(session.handle) == NVAPI_OK;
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

    if (TrySetAdaptiveSync(enabled)) {
        return true;
    }

    return TrySetDrsVrrMode(enabled);
}

} // namespace consolemode::vrr
