#include "adlx_vrr_backend.h"

#include "SDK/Include/IDisplaySettings.h"
#include "SDK/Include/IDisplays.h"

#include <windows.h>

#include <algorithm>
#include <cctype>
#include <string>
#include <vector>

namespace consolemode::vrr {

namespace {

std::string ToLowerAscii(const char* s) {
    if (s == nullptr) {
        return {};
    }
    std::string out(s);
    std::transform(out.begin(), out.end(), out.begin(), [](unsigned char c) {
        return static_cast<char>(std::tolower(c));
    });
    return out;
}

std::string ResolveWindowsPrimaryMonitorFriendlyName() {
    std::wstring primary_gdi_name;
    DISPLAY_DEVICEW dd{};
    dd.cb = sizeof(dd);
    for (DWORD i = 0; EnumDisplayDevicesW(nullptr, i, &dd, 0); ++i) {
        if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0 &&
            (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0) {
            primary_gdi_name = dd.DeviceName;
            break;
        }
        dd = {};
        dd.cb = sizeof(dd);
    }
    if (primary_gdi_name.empty()) {
        return {};
    }

    UINT32 path_count = 0;
    UINT32 mode_count = 0;
    if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &path_count, &mode_count) != ERROR_SUCCESS ||
        path_count == 0) {
        return {};
    }

    std::vector<DISPLAYCONFIG_PATH_INFO> paths(path_count);
    std::vector<DISPLAYCONFIG_MODE_INFO> modes(std::max<UINT32>(1u, mode_count));
    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &path_count, paths.data(), &mode_count, modes.data(), nullptr) != ERROR_SUCCESS) {
        return {};
    }

    for (UINT32 i = 0; i < path_count; ++i) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src_name{};
        src_name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
        src_name.header.size = sizeof(src_name);
        src_name.header.adapterId = paths[i].sourceInfo.adapterId;
        src_name.header.id = paths[i].sourceInfo.id;
        if (DisplayConfigGetDeviceInfo(&src_name.header) != ERROR_SUCCESS) {
            continue;
        }

        if (_wcsicmp(src_name.viewGdiDeviceName, primary_gdi_name.c_str()) != 0) {
            continue;
        }

        DISPLAYCONFIG_TARGET_DEVICE_NAME tgt_name{};
        tgt_name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
        tgt_name.header.size = sizeof(tgt_name);
        tgt_name.header.adapterId = paths[i].targetInfo.adapterId;
        tgt_name.header.id = paths[i].targetInfo.id;
        if (DisplayConfigGetDeviceInfo(&tgt_name.header) != ERROR_SUCCESS) {
            continue;
        }

        if (tgt_name.monitorFriendlyDeviceName[0] != L'\0') {
            int needed = WideCharToMultiByte(CP_UTF8, 0, tgt_name.monitorFriendlyDeviceName, -1, nullptr, 0, nullptr, nullptr);
            if (needed > 1) {
                std::string utf8(static_cast<size_t>(needed - 1), '\0');
                WideCharToMultiByte(CP_UTF8, 0, tgt_name.monitorFriendlyDeviceName, -1, utf8.data(), needed, nullptr, nullptr);
                return ToLowerAscii(utf8.c_str());
            }
        }
    }

    return {};
}

} // namespace

AdlxVrrBackend::~AdlxVrrBackend() {
    Shutdown();
}

bool AdlxVrrBackend::Initialize() {
    if (initialized_) {
        return true;
    }

    if (ADLX_SUCCEEDED(helper_.Initialize())) {
        initialized_ = true;
        return true;
    }

    return false;
}

void AdlxVrrBackend::Shutdown() {
    if (initialized_) {
        helper_.Terminate();
        initialized_ = false;
    }
}

bool AdlxVrrBackend::QueryOrMutatePrimaryFreeSync(
    bool mutate,
    bool desired_enabled,
    bool& out_supported,
    bool& out_enabled) const {
    out_supported = false;
    out_enabled = false;
    if (!initialized_) {
        return false;
    }

    adlx::IADLXSystem* system_services = helper_.GetSystemServices();
    if (system_services == nullptr) {
        return false;
    }

    // All ADLX smart pointers remain strictly scoped here so zero COM interfaces outlive Terminate().
    adlx::IADLXDisplayServicesPtr display_services;
    if (ADLX_FAILED(system_services->GetDisplaysServices(&display_services)) || !display_services) {
        return false;
    }

    adlx::IADLXDisplayListPtr display_list;
    if (ADLX_FAILED(display_services->GetDisplays(&display_list)) || !display_list) {
        return false;
    }

    const adlx_uint count = display_list->Size();
    if (count == 0) {
        return false;
    }

    const std::string primary_friendly = ResolveWindowsPrimaryMonitorFriendlyName();
    adlx::IADLXDisplayPtr target_display;

    if (!primary_friendly.empty()) {
        for (adlx_uint i = 0; i < count; ++i) {
            adlx::IADLXDisplayPtr candidate;
            if (ADLX_FAILED(display_list->At(i, &candidate)) || !candidate) {
                continue;
            }
            const char* name_ptr = nullptr;
            if (ADLX_SUCCEEDED(candidate->Name(&name_ptr)) && name_ptr != nullptr) {
                const std::string adlx_name = ToLowerAscii(name_ptr);
                if (!adlx_name.empty() &&
                    (adlx_name == primary_friendly ||
                     adlx_name.find(primary_friendly) != std::string::npos ||
                     primary_friendly.find(adlx_name) != std::string::npos)) {
                    target_display = candidate;
                    break;
                }
            }
        }
    }

    // On single-display systems (or if EDID friendly name is unavailable), fall back to display 0.
    if (!target_display && (count == 1 || primary_friendly.empty())) {
        display_list->At(0, &target_display);
    }

    if (!target_display) {
        return false;
    }

    adlx::IADLXDisplayFreeSyncPtr free_sync;
    if (ADLX_FAILED(display_services->GetFreeSync(target_display, &free_sync)) || !free_sync) {
        return false;
    }

    adlx_bool supported = false;
    if (ADLX_SUCCEEDED(free_sync->IsSupported(&supported)) && supported) {
        out_supported = true;
        if (mutate) {
            if (ADLX_SUCCEEDED(free_sync->SetEnabled(desired_enabled ? true : false))) {
                out_enabled = desired_enabled;
                return true;
            }
            return false;
        }

        adlx_bool enabled = false;
        if (ADLX_SUCCEEDED(free_sync->IsEnabled(&enabled))) {
            out_enabled = (enabled != false);
        }
        return true;
    }

    return false;
}

bool AdlxVrrBackend::IsSupported() const {
    bool supported = false;
    bool enabled = false;
    QueryOrMutatePrimaryFreeSync(false, false, supported, enabled);
    return supported;
}

bool AdlxVrrBackend::IsEnabled() const {
    bool supported = false;
    bool enabled = false;
    if (QueryOrMutatePrimaryFreeSync(false, false, supported, enabled) && supported) {
        return enabled;
    }
    return false;
}

bool AdlxVrrBackend::SetEnabled(bool enabled) {
    bool supported = false;
    bool out_enabled = false;
    return QueryOrMutatePrimaryFreeSync(true, enabled, supported, out_enabled);
}

} // namespace consolemode::vrr
