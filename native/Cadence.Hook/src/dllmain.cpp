#include "cadence/hook_init_policy.h"
#include "d3d11_rri_hook.h"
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
#include <cstring>
#include <string>

namespace {

constexpr DWORD kLateLoadPollIntervalMs = 250;
constexpr int kLateLoadMaxAttempts = 120; // 30 seconds max late-load watch window

HANDLE g_shutdown_event = nullptr;
std::atomic<bool> g_timer_boosted{false};
std::atomic<bool> g_attach_attempted{false};
std::atomic<bool> g_module_pinned{false};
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

void TransitionPhaseCas(cadence::init_policy::HookInitPhase (*next_fn)(cadence::init_policy::HookInitPhase, bool), bool flag) noexcept {
    uint32_t observed = g_init_phase.load(std::memory_order_acquire);
    for (;;) {
        const auto current = static_cast<cadence::init_policy::HookInitPhase>(observed);
        const auto desired = next_fn(current, flag);
        if (desired == current) {
            return;
        }
        if (g_init_phase.compare_exchange_weak(
                observed,
                static_cast<uint32_t>(desired),
                std::memory_order_acq_rel,
                std::memory_order_acquire)) {
            return;
        }
    }
}

cadence::init_policy::HookInitPhase DetachAdapter(cadence::init_policy::HookInitPhase current, bool) noexcept {
    return cadence::init_policy::EvaluateProcessDetach(current);
}

DWORD WINAPI HookInitThread(LPVOID) {
    if (timeBeginPeriod(1) == TIMERR_NOERROR) {
        g_timer_boosted.store(true, std::memory_order_release);
    }

    const bool runtime_ok = cadence::hook_runtime::Initialize();
    TransitionPhaseCas(cadence::init_policy::EvaluateRuntimeInit, runtime_ok);

    const auto current_phase = static_cast<cadence::init_policy::HookInitPhase>(
        g_init_phase.load(std::memory_order_acquire));
    if (!runtime_ok || !cadence::init_policy::IsHookReady(current_phase)) {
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

// Internal in-process diagnostic seams (not currently queried by the C# host, which relies on
// LoadLibraryW failure for attach errors and IPC hooked_pid / heartbeat_ms for runtime readiness).
extern "C" __declspec(dllexport) uint32_t __cdecl cadence_hook_get_init_phase() {
    return g_init_phase.load(std::memory_order_acquire);
}

extern "C" __declspec(dllexport) uint32_t __cdecl cadence_hook_get_attach_failure_reason() {
    return g_attach_failure_reason.load(std::memory_order_acquire);
}

extern "C" __declspec(dllexport) uint32_t __cdecl cadence_hook_export_rri_inventory_json(
    char* buffer,
    uint32_t buffer_size) {
    std::string json;
    if (!cadence::d3d11_rri::ExportInventoryJson(json) || json.empty()) {
        if (buffer != nullptr && buffer_size > 0u) {
            buffer[0] = '\0';
        }
        return 0u;
    }
    const size_t len = json.size();
    if (len > UINT32_MAX - 1u) {
        if (buffer != nullptr && buffer_size > 0u) {
            buffer[0] = '\0';
        }
        return 0u;
    }
    if (buffer != nullptr && buffer_size > 0u) {
        const size_t copy_len = (len < static_cast<size_t>(buffer_size - 1u))
            ? len
            : static_cast<size_t>(buffer_size - 1u);
        if (copy_len > 0u) {
            std::memcpy(buffer, json.data(), copy_len);
        }
        buffer[copy_len] = '\0';
    }
    return static_cast<uint32_t>(len);
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID /*lpvReserved*/) {
    switch (reason) {
        case DLL_PROCESS_ATTACH: {
            DisableThreadLibraryCalls(module);

            // Prevent repeated attach attempts (e.g., if a previous attempt failed after pinning)
            // from spawning duplicate workers or overwriting the recorded terminal failure state.
            if (g_attach_attempted.exchange(true, std::memory_order_acq_rel)) {
                return FALSE;
            }

            // Loader-lock safety:
            // Create the shutdown event BEFORE pinning so a CreateEventW failure can return FALSE
            // before GET_MODULE_HANDLE_EX_FLAG_PIN is applied. No waits, COM, IPC, or hook teardown
            // run inside DllMain.
            HANDLE shutdown_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (shutdown_event == nullptr) {
                RecordAttachDecision(
                    cadence::init_policy::EvaluateProcessAttach(false, false, false, false));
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
                const auto decision =
                    cadence::init_policy::EvaluateProcessAttach(false, true, false, false);
                RecordAttachDecision(decision);
                if (decision.should_close_shutdown_event) {
                    CloseHandle(shutdown_event);
                }
                return FALSE;
            }

            g_module_pinned.store(true, std::memory_order_release);

            // Publish shutdown event before spawning the worker thread so the thread sees a valid handle.
            g_shutdown_event = shutdown_event;
            HANDLE init_thread = CreateThread(nullptr, 0, HookInitThread, nullptr, 0, nullptr);
            const auto decision =
                cadence::init_policy::EvaluateProcessAttach(false, true, true, init_thread != nullptr);
            RecordAttachDecision(decision);

            if (!decision.allow_attach) {
                // Safe under Loader Lock: no worker thread was created, so closing the local event handle
                // cannot race with HookInitThread.
                // NOTE: Because GET_MODULE_HANDLE_EX_FLAG_PIN already succeeded, returning FALSE causes
                // LoadLibraryW to fail with ERROR_DLL_INIT_FAILED, but the module intentionally remains
                // mapped in an INERT state until process exit (no hooks, no worker thread, no IPC
                // heartbeat, g_shutdown_event == nullptr, and g_attach_attempted prevents re-entry).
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
            // Per Microsoft DllMain docs, DLL_PROCESS_DETACH can also be invoked when a previous
            // DLL_PROCESS_ATTACH returned FALSE during LoadLibraryW. EvaluateProcessDetach preserves
            // terminal failure states (AttachFailed / RuntimeInitFailed) and g_attach_failure_reason.
            TransitionPhaseCas(DetachAdapter, false);
            if (g_shutdown_event != nullptr) {
                SetEvent(g_shutdown_event);
            }
            // Never wait on threads or tear down hooks/COM/IPC under the Loader Lock; Windows reclaims
            // handles, threads, and timer resolution on process exit.
            g_timer_boosted.store(false, std::memory_order_relaxed);
            return TRUE;

        default:
            break;
    }

    return TRUE;
}
