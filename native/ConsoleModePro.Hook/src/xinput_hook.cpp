#include "xinput_hook.h"
#include "hook_runtime.h"
#include "overlay_renderer.h"

#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>

namespace consolemode::xinput_hook {

namespace {

struct XInputGamepadRaw {
    WORD buttons;
    BYTE left_trigger;
    BYTE right_trigger;
    SHORT thumb_lx;
    SHORT thumb_ly;
    SHORT thumb_rx;
    SHORT thumb_ry;
};

struct XInputStateRaw {
    DWORD packet_number;
    XInputGamepadRaw gamepad;
};

using XInputGetStateFn = DWORD(WINAPI*)(DWORD user_index, XInputStateRaw* state);

thread_local bool t_allow_overlay_xinput = false;

std::mutex g_xinput_mutex;
std::atomic<bool> g_any_hooked{false};

struct ModuleHookSlot {
    const wchar_t* dll_name = nullptr;
    bool attempted_get_state = false;
    bool attempted_get_state_ex = false;
    bool hooked_get_state = false;
    bool hooked_get_state_ex = false;
};

ModuleHookSlot g_slots[3] = {
    { L"xinput1_4.dll", false, false, false, false },
    { L"xinput1_3.dll", false, false, false, false },
    { L"xinput9_1_0.dll", false, false, false, false },
};

XInputGetStateFn g_orig_get_state[3] = { nullptr, nullptr, nullptr };
XInputGetStateFn g_orig_get_state_ex[3] = { nullptr, nullptr, nullptr };

DWORD CallFilteredXInput(XInputGetStateFn orig_fn, DWORD user_index, XInputStateRaw* state) {
    if (orig_fn == nullptr) {
        return ERROR_DEVICE_NOT_CONNECTED;
    }

    const DWORD result = orig_fn(user_index, state);
    if (result == ERROR_SUCCESS &&
        state != nullptr &&
        !t_allow_overlay_xinput &&
        overlay::ShouldBlockGameInput()) {
        std::memset(&state->gamepad, 0, sizeof(state->gamepad));
    }

    return result;
}

DWORD WINAPI HookedGetState0(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state[0], user_index, state);
}

DWORD WINAPI HookedGetState1(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state[1], user_index, state);
}

DWORD WINAPI HookedGetState2(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state[2], user_index, state);
}

DWORD WINAPI HookedGetStateEx0(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state_ex[0], user_index, state);
}

DWORD WINAPI HookedGetStateEx1(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state_ex[1], user_index, state);
}

DWORD WINAPI HookedGetStateEx2(DWORD user_index, XInputStateRaw* state) {
    return CallFilteredXInput(g_orig_get_state_ex[2], user_index, state);
}

constexpr XInputGetStateFn kGetStateDetours[3] = {
    &HookedGetState0,
    &HookedGetState1,
    &HookedGetState2,
};

constexpr XInputGetStateFn kGetStateExDetours[3] = {
    &HookedGetStateEx0,
    &HookedGetStateEx1,
    &HookedGetStateEx2,
};

} // namespace

ScopedOverlayXInputAllow::ScopedOverlayXInputAllow()
    : prev_(t_allow_overlay_xinput) {
    t_allow_overlay_xinput = true;
}

ScopedOverlayXInputAllow::~ScopedOverlayXInputAllow() {
    t_allow_overlay_xinput = prev_;
}

void TryInstall() {
    std::lock_guard<std::mutex> lock(g_xinput_mutex);

    bool any_hooked = g_any_hooked.load(std::memory_order_relaxed);
    for (size_t i = 0; i < 3; ++i) {
        ModuleHookSlot& slot = g_slots[i];
        if (slot.attempted_get_state && slot.attempted_get_state_ex) {
            continue;
        }

        HMODULE mod = GetModuleHandleW(slot.dll_name);
        if (mod == nullptr) {
            continue;
        }

        if (!slot.attempted_get_state) {
            slot.attempted_get_state = true;
            void* target = reinterpret_cast<void*>(GetProcAddress(mod, "XInputGetState"));
            if (target != nullptr) {
                if (hook_runtime::CreateAndEnableHook(
                        target,
                        reinterpret_cast<void*>(kGetStateDetours[i]),
                        reinterpret_cast<void**>(&g_orig_get_state[i]))) {
                    slot.hooked_get_state = true;
                    any_hooked = true;
                }
            }
        }

        if (!slot.attempted_get_state_ex) {
            slot.attempted_get_state_ex = true;
            // Ordinal 100 is XInputGetStateEx (exposes Guide button on xinput1_4 / xinput1_3).
            void* target = reinterpret_cast<void*>(GetProcAddress(mod, reinterpret_cast<LPCSTR>(100)));
            if (target != nullptr) {
                if (hook_runtime::CreateAndEnableHook(
                        target,
                        reinterpret_cast<void*>(kGetStateExDetours[i]),
                        reinterpret_cast<void**>(&g_orig_get_state_ex[i]))) {
                    slot.hooked_get_state_ex = true;
                    any_hooked = true;
                }
            }
        }
    }

    g_any_hooked.store(any_hooked, std::memory_order_release);
}

bool IsHooked() {
    return g_any_hooked.load(std::memory_order_acquire);
}

void Shutdown() {
    std::lock_guard<std::mutex> lock(g_xinput_mutex);
    for (size_t i = 0; i < 3; ++i) {
        g_slots[i].attempted_get_state = false;
        g_slots[i].attempted_get_state_ex = false;
        g_slots[i].hooked_get_state = false;
        g_slots[i].hooked_get_state_ex = false;
        g_orig_get_state[i] = nullptr;
        g_orig_get_state_ex[i] = nullptr;
    }
    g_any_hooked.store(false, std::memory_order_release);
}

} // namespace consolemode::xinput_hook
