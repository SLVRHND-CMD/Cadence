#include "cadence/hook_init_policy.h"
#include "dxgi_hook.h"
#include "hook_runtime.h"
#include "opengl_hook.h"
#include "overlay_renderer.h"
#include "vulkan_hook.h"
#include "xinput_hook.h"

#include <windows.h>
#include <timeapi.h>

#include <atomic>
#include <cstdint>

namespace {

constexpr DWORD kLateLoadPollIntervalMs = 250;
constexpr int kLateLoadMaxAttempts = 120; // 30 seconds max late-load watch window

HANDLE g_shutdown_event = nullptr;
std::atomic<bool> g_timer_boosted{false};
std::atomic<uint32_t> g_init_phase{
    static_cast<uint32_t>(cadence::init_policy::HookInitPhase::NotStarted)};
std::atomic<uint32_t> g_attach_failure_reason{
    static_cast<uint32_t>(cadence::init_policy::AttachFailureReason::None)};

void RecordAttachDecision(const cadence::init_policy::AttachDecision& decision) noexcept {
    g_attach_failure_reason.store(
        static_cast<uint32_t>(decision.failure_reason),
        std::memory_order_release);
    g_init_phase.store(
        static_cast<uint32_t>(decision.next_phase),
        std::memory_order_release);
}

DWORD WINAPI HookInitThread(LPVOID) {
    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
        g_timer_boosted.store(true, std::memory_order_release);
    }

    const bool runtime_ok = cadence::hook_runtime::Initialize();
    const auto current_phase = static_cast<cadence::init_policy::HookInitPhase>(
        g_init_phase.load(std::memory_order_acquire));
    const auto next_phase = cadence::init_policy::EvaluateRuntimeInit(current_phase, runtime_ok);
    g_init_phase.store(static_cast<uint32_t>(next_phase), std::memory_order_release);

    if (!runtime_ok || !cadence::init_policy::IsHookReady(next_phase)) {
        // Leave IPC heartbeat/hooked_pid cleared so the host never reports an uninitialized hook as ready.
        return 0;
    }

    cadence::dxgi_hook::Initialize();
    cadence::opengl_hook::TryInstall();
    cadence::vulkan_hook::TryInstall();
    cadence::xinput_hook::TryInstall();

    for (int attempt = 0;
         attempt < kLateLoadMaxAttempts &&
         (!cadence::opengl_hook::IsHooked() ||
          !cadence::vulkan_hook::IsHooked() ||
          !cadence::xinput_hook::IsHooked());
         ++attempt) {
        if (g_shutdown_event != nullptr) {
            if (WaitForSingleObject(g_shutdown_event, kLateLoadPollIntervalMs) == WAIT_OBJECT_0) {
                break;
            }
        } else {
            Sleep(kLateLoadPollIntervalMs);
        }

        if (!cadence::opengl_hook::IsHooked()) {
            cadence::opengl_hook::TryInstall();
        }
        if (!cadence::vulkan_hook::IsHooked()) {
            cadence::vulkan_hook::TryInstall();
        }
        if (!cadence::xinput_hook::IsHooked()) {
            cadence::xinput_hook::TryInstall();
        }
    }

    return 0;
}

} // namespace

extern "C" __declspec(dllexport) uint32_t __cdecl cadence_hook_get_init_phase() {
    return g_init_phase.load(std::memory_order_acquire);
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID /*lpvReserved*/) {
    switch (reason) {
        case DLL_PROCESS_ATTACH: {
            DisableThreadLibraryCalls(module);

            // Loader-lock safety:
            // Create the shutdown event BEFORE pinning so a CreateEventW failure can return FALSE
            // and unload cleanly without leaking a pinned module. No waits, COM, IPC, or hook
            // teardown run inside DllMain.
            HANDLE shutdown_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (shutdown_event == nullptr) {
                RecordAttachDecision(cadence::init_policy::EvaluateProcessAttach(false, false, false));
                return FALSE;
            }

            // Pin the hook module for process lifetime so external FreeLibrary calls cannot
            // unmap executable pages while game threads are inside MinHook detours or FramePacer::Pace.
            // Refuse to attach if pinning fails rather than risking Loader-Lock teardown on unload.
            HMODULE pinned_module = nullptr;
            const BOOL pinned = GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&DllMain),
                &pinned_module);
            if (!pinned) {
                const auto decision = cadence::init_policy::EvaluateProcessAttach(true, false, false);
                RecordAttachDecision(decision);
                if (decision.should_close_shutdown_event) {
                    CloseHandle(shutdown_event);
                }
                return FALSE;
            }

            // Publish shutdown event before spawning the worker thread so the thread sees a valid handle.
            g_shutdown_event = shutdown_event;
            HANDLE init_thread = CreateThread(nullptr, 0, HookInitThread, nullptr, 0, nullptr);
            const auto decision = cadence::init_policy::EvaluateProcessAttach(true, true, init_thread != nullptr);
            RecordAttachDecision(decision);

            if (!decision.allow_attach) {
                // Safe under Loader Lock: no worker thread was created, so closing the local event handle
                // cannot race with HookInitThread. Returning FALSE causes LoadLibraryW to fail with
                // ERROR_DLL_INIT_FAILED instead of falsely reporting a ready hook.
                g_shutdown_event = nullptr;
                if (decision.should_close_shutdown_event) {
                    CloseHandle(shutdown_event);
                }
                return FALSE;
            }

            CloseHandle(init_thread);
            break;
        }

        case DLL_PROCESS_DETACH:
            g_init_phase.store(
                static_cast<uint32_t>(cadence::init_policy::HookInitPhase::Detaching),
                std::memory_order_release);
            if (g_shutdown_event != nullptr) {
                SetEvent(g_shutdown_event);
            }
            // Because the module is pinned on attach, detach only runs during process termination
            // (Windows skips DLL_PROCESS_DETACH when DLL_PROCESS_ATTACH returns FALSE). Never wait on
            // threads or tear down hooks/COM under the Loader Lock; Windows reclaims handles, threads,
            // and timer resolution on process exit.
            g_timer_boosted.store(false, std::memory_order_relaxed);
            return TRUE;

        default:
            break;
    }

    return TRUE;
}
