#include "dxgi_hook.h"
#include "hook_runtime.h"
#include "opengl_hook.h"
#include "overlay_renderer.h"
#include "vulkan_hook.h"

#include <windows.h>
#include <timeapi.h>

#include <atomic>

namespace {

constexpr DWORD kLateLoadPollIntervalMs = 250;
constexpr int kLateLoadMaxAttempts = 120; // 30 seconds max late-load watch window

HANDLE g_init_thread = nullptr;
HANDLE g_shutdown_event = nullptr;
std::atomic<bool> g_timer_boosted{false};

DWORD WINAPI HookInitThread(LPVOID) {
    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
        g_timer_boosted.store(true, std::memory_order_release);
    }

    if (!consolemode::hook_runtime::Initialize()) {
        return 0;
    }

    consolemode::dxgi_hook::Initialize();
    consolemode::opengl_hook::TryInstall();
    consolemode::vulkan_hook::TryInstall();

    for (int attempt = 0;
         attempt < kLateLoadMaxAttempts &&
         (!consolemode::opengl_hook::IsHooked() || !consolemode::vulkan_hook::IsHooked());
         ++attempt) {
        if (g_shutdown_event != nullptr) {
            if (WaitForSingleObject(g_shutdown_event, kLateLoadPollIntervalMs) == WAIT_OBJECT_0) {
                break;
            }
        } else {
            Sleep(kLateLoadPollIntervalMs);
        }

        if (!consolemode::opengl_hook::IsHooked()) {
            consolemode::opengl_hook::TryInstall();
        }
        if (!consolemode::vulkan_hook::IsHooked()) {
            consolemode::vulkan_hook::TryInstall();
        }
    }

    return 0;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID lpvReserved) {
    switch (reason) {
        case DLL_PROCESS_ATTACH: {
            DisableThreadLibraryCalls(module);
            // Pin the hook module for process lifetime so external FreeLibrary calls cannot
            // unmap executable pages while game threads are inside MinHook detours or FramePacer::Pace.
            HMODULE pinned_module = nullptr;
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&DllMain),
                &pinned_module);
            g_shutdown_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            g_init_thread = CreateThread(nullptr, 0, HookInitThread, nullptr, 0, nullptr);
            break;
        }

        case DLL_PROCESS_DETACH:
            if (g_shutdown_event != nullptr) {
                SetEvent(g_shutdown_event);
            }

            if (lpvReserved != nullptr) {
                // Process is terminating (ExitProcess): OS holds the Loader Lock, other threads
                // may already be terminated, and winmm.dll may already be detached. Windows
                // automatically cleans up process timer resolution on exit.
                g_timer_boosted.store(false, std::memory_order_relaxed);
                return TRUE;
            }

            // Explicit dynamic unload (FreeLibrary): perform orderly teardown.
            if (g_init_thread != nullptr) {
                WaitForSingleObject(g_init_thread, 1500);
                CloseHandle(g_init_thread);
                g_init_thread = nullptr;
            }
            if (g_shutdown_event != nullptr) {
                CloseHandle(g_shutdown_event);
                g_shutdown_event = nullptr;
            }

            consolemode::hook_runtime::DisableAllHooks();
            consolemode::overlay::Shutdown();
            consolemode::dxgi_hook::Shutdown();
            consolemode::opengl_hook::Shutdown();
            consolemode::vulkan_hook::Shutdown();
            consolemode::hook_runtime::Shutdown();

            if (g_timer_boosted.exchange(false, std::memory_order_acq_rel)) {
                timeEndPeriod(1);
            }
            break;

        default:
            break;
    }

    return TRUE;
}
