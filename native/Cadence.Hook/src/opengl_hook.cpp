#include "opengl_hook.h"
#include "hook_runtime.h"
#include "overlay_renderer.h"

#include <windows.h>

#include <atomic>
#include <mutex>

namespace cadence::opengl_hook {

namespace {

using WglSwapBuffersFn = BOOL(WINAPI*)(HDC);
using WglDeleteContextFn = BOOL(WINAPI*)(HGLRC);

WglSwapBuffersFn g_orig_wgl_swap_buffers = nullptr;
WglDeleteContextFn g_orig_wgl_delete_context = nullptr;

std::mutex g_gl_hook_mutex;
std::atomic<bool> g_hooked{false};

void OpenGLOverlayCallback(
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed,
    void* user_data) {
    overlay::RenderOpenGLFrame(static_cast<HDC>(user_data), telemetry, active_flags, state, out_config_changed);
}

BOOL WINAPI HookedWglSwapBuffers(HDC hdc) {
    hook_runtime::ScopedPresentScope scope;
    hook_runtime::ProcessPresentBoundary(
        ipc::GraphicsApi::OpenGL,
        scope.DepthBefore(),
        &OpenGLOverlayCallback,
        hdc);
    return g_orig_wgl_swap_buffers(hdc);
}

BOOL WINAPI HookedWglDeleteContext(HGLRC hglrc) {
    overlay::OnOpenGLContextDeleting(hglrc);
    return g_orig_wgl_delete_context(hglrc);
}

} // namespace

bool TryInstall() {
    if (g_hooked.load(std::memory_order_acquire)) {
        return true;
    }

    std::lock_guard<std::mutex> lock(g_gl_hook_mutex);
    if (g_hooked.load(std::memory_order_acquire)) {
        return true;
    }

    // Never call LoadLibraryW here: only hook OpenGL if the game already loaded opengl32.dll.
    HMODULE opengl_mod = GetModuleHandleW(L"opengl32.dll");
    if (opengl_mod == nullptr) {
        return false;
    }

    void* swap_addr = reinterpret_cast<void*>(GetProcAddress(opengl_mod, "wglSwapBuffers"));
    void* del_addr = reinterpret_cast<void*>(GetProcAddress(opengl_mod, "wglDeleteContext"));
    if (swap_addr == nullptr) {
        return false;
    }

    if (!hook_runtime::CreateAndEnableHook(
            swap_addr,
            reinterpret_cast<void*>(&HookedWglSwapBuffers),
            reinterpret_cast<void**>(&g_orig_wgl_swap_buffers))) {
        return false;
    }

    if (del_addr != nullptr) {
        hook_runtime::CreateAndEnableHook(
            del_addr,
            reinterpret_cast<void*>(&HookedWglDeleteContext),
            reinterpret_cast<void**>(&g_orig_wgl_delete_context));
    }

    g_hooked.store(true, std::memory_order_release);
    return true;
}

bool IsHooked() {
    return g_hooked.load(std::memory_order_acquire);
}

void Shutdown() {
    std::lock_guard<std::mutex> lock(g_gl_hook_mutex);
    g_hooked.store(false, std::memory_order_release);
}

} // namespace cadence::opengl_hook
