#include "overlay_renderer.h"
#include "dxgi_hook.h"
#include "hook_runtime.h"
#include "xinput_hook.h"

#include <windows.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_4.h>

#include <imgui.h>
#include <imgui_impl_dx11.h>
#include <imgui_impl_dx12.h>
#include <imgui_impl_opengl3.h>
#include <imgui_impl_vulkan.h>
#include <imgui_impl_win32.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <mutex>
#include <unordered_map>
#include <vector>

extern IMGUI_IMPL_API LRESULT ImGui_ImplWin32_WndProcHandler(
    HWND hWnd,
    UINT msg,
    WPARAM wParam,
    LPARAM lParam);

namespace consolemode::overlay {

namespace {

enum class BackendKind {
    None,
    Dx11,
    Dx12,
    OpenGL,
    Vulkan
};

// Minimal dynamic XInput structs so we never statically link xinput.lib.
struct XInputGamepadRaw {
    WORD buttons;
    BYTE left_trigger;
    BYTE right_trigger;
    SHORT thumb_lx;
    SHORT thumb_ly;
    SHORT thumb_rx;
    SHORT thumb_ry;
};

struct XInputStateExRaw {
    DWORD packet_number;
    XInputGamepadRaw gamepad;
    DWORD reserved_ex;
};

using XInputGetStateFn = DWORD(WINAPI*)(DWORD user_index, XInputStateExRaw* state);

struct SrvHeapAllocator {
    static constexpr size_t kCapacity = 32;
    D3D12_CPU_DESCRIPTOR_HANDLE cpu_start{};
    D3D12_GPU_DESCRIPTOR_HANDLE gpu_start{};
    UINT increment = 0;
    std::array<bool, kCapacity> used{};

    void Init(ID3D12Device* device, ID3D12DescriptorHeap* heap) {
        cpu_start = heap->GetCPUDescriptorHandleForHeapStart();
        gpu_start = heap->GetGPUDescriptorHandleForHeapStart();
        increment = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        used.fill(false);
    }

    void Alloc(D3D12_CPU_DESCRIPTOR_HANDLE* out_cpu, D3D12_GPU_DESCRIPTOR_HANDLE* out_gpu) {
        for (size_t i = 0; i < kCapacity; ++i) {
            if (!used[i]) {
                used[i] = true;
                out_cpu->ptr = cpu_start.ptr + (i * increment);
                out_gpu->ptr = gpu_start.ptr + (i * increment);
                return;
            }
        }
        out_cpu->ptr = 0;
        out_gpu->ptr = 0;
    }

    void Free(D3D12_CPU_DESCRIPTOR_HANDLE cpu, D3D12_GPU_DESCRIPTOR_HANDLE) {
        if (increment == 0 || cpu.ptr < cpu_start.ptr) {
            return;
        }
        const size_t idx = static_cast<size_t>((cpu.ptr - cpu_start.ptr) / increment);
        if (idx < kCapacity) {
            used[idx] = false;
        }
    }
};

struct Dx12FrameContext {
    ID3D12CommandAllocator* cmd_alloc = nullptr;
    ID3D12Resource* backbuffer = nullptr;
    D3D12_CPU_DESCRIPTOR_HANDLE rtv{};
    UINT64 fence_value = 0;
};

std::mutex g_overlay_mutex;
std::mutex g_imgui_ctx_mutex;

BackendKind g_backend = BackendKind::None;
bool g_imgui_ctx_ready = false;
HWND g_hwnd = nullptr;
std::atomic<WNDPROC> g_orig_wndproc{nullptr};
std::atomic<bool> g_wndproc_is_unicode{true};

// Lock-free flags read by HookedWndProc and xinput_hook
std::atomic<bool> g_menu_open_atomic{false};
std::atomic<uint64_t> g_input_block_grace_until_ms{0};
std::atomic<bool> g_close_requested_atomic{false};
std::atomic<bool> g_want_capture_mouse{false};
std::atomic<bool> g_want_capture_keyboard{false};

void SetMenuOpenAtomic(bool open) {
    const bool prev = g_menu_open_atomic.exchange(open, std::memory_order_acq_rel);
    if (!prev && open) {
        // Ensure any secondary XInput DLL loaded late by the game is hooked as soon as menu opens.
        xinput_hook::TryInstall();
    } else if (prev && !open) {
        // Keep game input suppressed briefly after closing so button release (e.g. B/A)
        // does not leak into the game on the same press.
        g_input_block_grace_until_ms.store(GetTickCount64() + 200u, std::memory_order_release);
    }
}

// Dynamic XInput loader
std::mutex g_xinput_mutex;
HMODULE g_xinput_module = nullptr;
XInputGetStateFn g_xinput_get_state = nullptr;
bool g_xinput_loaded = false;

// DX11 backend state
ID3D11Device* g_dx11_device = nullptr;
ID3D11DeviceContext* g_dx11_context = nullptr;
ID3D11RenderTargetView* g_dx11_rtv = nullptr;

struct ScopedDx12QueueRef {
    ScopedDx12QueueRef() = default;
    ~ScopedDx12QueueRef() { Reset(); }

    ScopedDx12QueueRef(const ScopedDx12QueueRef&) = delete;
    ScopedDx12QueueRef& operator=(const ScopedDx12QueueRef&) = delete;

    ID3D12CommandQueue* Get() const noexcept { return queue_; }

    void Reset(ID3D12CommandQueue* queue = nullptr) noexcept {
        if (queue_ != nullptr) {
            queue_->Release();
        }
        queue_ = queue;
    }

private:
    ID3D12CommandQueue* queue_ = nullptr;
};

// DX12 backend state
ID3D12Device* g_dx12_device = nullptr;
// Non-owning identity pointer only (never dereferenced); used to detect queue changes and destruction callbacks.
ID3D12CommandQueue* g_dx12_active_queue = nullptr;
ID3D12DescriptorHeap* g_dx12_srv_heap = nullptr;
ID3D12DescriptorHeap* g_dx12_rtv_heap = nullptr;
ID3D12GraphicsCommandList* g_dx12_cmd_list = nullptr;
ID3D12Fence* g_dx12_fence = nullptr;
HANDLE g_dx12_fence_event = nullptr;
UINT64 g_dx12_fence_last_value = 0;
SrvHeapAllocator g_srv_allocator{};
std::vector<Dx12FrameContext> g_dx12_frames;
DXGI_FORMAT g_dx12_rtv_format = DXGI_FORMAT_UNKNOWN;
UINT g_dx12_buffer_count = 0;

// OpenGL3 backend state (loaded dynamically from already-loaded opengl32.dll)
using WglGetCurrentContextFn = HGLRC(WINAPI*)();
using WglGetProcAddressFn = PROC(WINAPI*)(LPCSTR);
using GlGetIntegervFn = void(WINAPI*)(unsigned int pname, int* params);
using GlBindFramebufferFn = void(WINAPI*)(unsigned int target, unsigned int framebuffer);

constexpr unsigned int kGlDrawFramebufferBinding = 0x8CA6u;
constexpr unsigned int kGlFramebuffer = 0x8D40u;

HGLRC g_gl_context = nullptr;
HWND g_gl_hwnd = nullptr;
HGLRC g_gl_failed_context = nullptr;
GlGetIntegervFn g_gl_get_integerv = nullptr;
GlBindFramebufferFn g_gl_bind_framebuffer = nullptr;

// Vulkan backend state (dynamic function pointers; zero static vulkan-1 linkage)
struct VulkanDispatch {
    PFN_vkGetInstanceProcAddr GetInstanceProcAddr = nullptr;
    PFN_vkGetDeviceProcAddr GetDeviceProcAddr = nullptr;
    PFN_vkDeviceWaitIdle DeviceWaitIdle = nullptr;
    PFN_vkCreateRenderPass CreateRenderPass = nullptr;
    PFN_vkDestroyRenderPass DestroyRenderPass = nullptr;
    PFN_vkCreateImageView CreateImageView = nullptr;
    PFN_vkDestroyImageView DestroyImageView = nullptr;
    PFN_vkCreateFramebuffer CreateFramebuffer = nullptr;
    PFN_vkDestroyFramebuffer DestroyFramebuffer = nullptr;
    PFN_vkCreateCommandPool CreateCommandPool = nullptr;
    PFN_vkDestroyCommandPool DestroyCommandPool = nullptr;
    PFN_vkAllocateCommandBuffers AllocateCommandBuffers = nullptr;
    PFN_vkResetCommandBuffer ResetCommandBuffer = nullptr;
    PFN_vkBeginCommandBuffer BeginCommandBuffer = nullptr;
    PFN_vkEndCommandBuffer EndCommandBuffer = nullptr;
    PFN_vkCmdBeginRenderPass CmdBeginRenderPass = nullptr;
    PFN_vkCmdEndRenderPass CmdEndRenderPass = nullptr;
    PFN_vkCreateFence CreateFence = nullptr;
    PFN_vkDestroyFence DestroyFence = nullptr;
    PFN_vkWaitForFences WaitForFences = nullptr;
    PFN_vkResetFences ResetFences = nullptr;
    PFN_vkCreateSemaphore CreateVkSemaphore = nullptr;
    PFN_vkDestroySemaphore DestroySemaphore = nullptr;
    PFN_vkQueueSubmit QueueSubmit = nullptr;
};

struct VulkanFrameSlot {
    VkImageView image_view = VK_NULL_HANDLE;
    VkFramebuffer framebuffer = VK_NULL_HANDLE;
    VkCommandPool cmd_pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd_buf = VK_NULL_HANDLE;
    VkFence fence = VK_NULL_HANDLE;
    VkSemaphore semaphore = VK_NULL_HANDLE;
    bool fence_submitted = false;
};

struct VkImGuiLoaderContext {
    VkInstance instance = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    PFN_vkGetInstanceProcAddr get_instance_proc_addr = nullptr;
    PFN_vkGetDeviceProcAddr get_device_proc_addr = nullptr;
};

VulkanDispatch g_vk_dispatch{};
VkInstance g_vk_instance = VK_NULL_HANDLE;
VkPhysicalDevice g_vk_physical_device = VK_NULL_HANDLE;
VkDevice g_vk_device = VK_NULL_HANDLE;
VkQueue g_vk_queue = VK_NULL_HANDLE;
uint32_t g_vk_queue_family = 0;
uint32_t g_vk_api_version = VK_API_VERSION_1_0;
VkSwapchainKHR g_vk_swapchain = VK_NULL_HANDLE;
VkSwapchainKHR g_vk_failed_swapchain = VK_NULL_HANDLE;
HWND g_vk_hwnd = nullptr;
VkFormat g_vk_format = VK_FORMAT_UNDEFINED;
VkExtent2D g_vk_extent{};
VkRenderPass g_vk_render_pass = VK_NULL_HANDLE;
std::vector<VulkanFrameSlot> g_vk_frames;

void EnsureXInputLoaded() {
    if (g_xinput_loaded) {
        return;
    }
    g_xinput_loaded = true;

    const wchar_t* candidates[] = { L"xinput1_4.dll", L"xinput9_1_0.dll", L"xinput1_3.dll" };
    for (const wchar_t* dll : candidates) {
        g_xinput_module = LoadLibraryExW(dll, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (g_xinput_module != nullptr) {
            break;
        }
    }

    if (g_xinput_module != nullptr) {
        // Ordinal 100 is XInputGetStateEx which includes the Xbox Guide button (0x0400).
        g_xinput_get_state = reinterpret_cast<XInputGetStateFn>(
            GetProcAddress(g_xinput_module, reinterpret_cast<LPCSTR>(100)));
        if (g_xinput_get_state == nullptr) {
            g_xinput_get_state = reinterpret_cast<XInputGetStateFn>(
                GetProcAddress(g_xinput_module, "XInputGetState"));
        }
    }
}

bool PollControllerChord() {
    std::lock_guard<std::mutex> xinput_lock(g_xinput_mutex);
    EnsureXInputLoaded();
    if (g_xinput_get_state == nullptr) {
        return false;
    }

    xinput_hook::ScopedOverlayXInputAllow xinput_allow;

    constexpr uint64_t kDisconnectedRetryMs = 2500u;
    static std::array<uint64_t, 4> next_retry_ms{ 0, 0, 0, 0 };
    const uint64_t now_ms = GetTickCount64();

    for (DWORD i = 0; i < 4; ++i) {
        if (next_retry_ms[i] != 0 && now_ms < next_retry_ms[i]) {
            continue;
        }

        XInputStateExRaw state{};
        if (g_xinput_get_state(i, &state) == ERROR_SUCCESS) {
            next_retry_ms[i] = 0;
            if (MatchOverlayChord(
                    hook_runtime::OverlayChordPreset(),
                    state.gamepad.buttons,
                    state.gamepad.left_trigger,
                    state.gamepad.right_trigger)) {
                return true;
            }
        } else {
            next_retry_ms[i] = now_ms + kDisconnectedRetryMs;
        }
    }
    return false;
}

bool PollKeyboardHotkey() {
    const HWND fg = GetForegroundWindow();
    if (fg == nullptr) {
        return false;
    }

    DWORD fg_pid = 0;
    GetWindowThreadProcessId(fg, &fg_pid);
    if (fg_pid != GetCurrentProcessId()) {
        return false;
    }

    const bool alt_down = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
    if (!alt_down) {
        return false;
    }

    int target_vk = 'C';
    switch (static_cast<ipc::OverlayKeyboardHotkey>(hook_runtime::OverlayKeyboardHotkey())) {
        case ipc::OverlayKeyboardHotkey::AltEnd:
            target_vk = VK_END;
            break;
        case ipc::OverlayKeyboardHotkey::AltF8:
            target_vk = VK_F8;
            break;
        case ipc::OverlayKeyboardHotkey::AltC:
        default:
            target_vk = 'C';
            break;
    }

    const bool key_down = (GetAsyncKeyState(target_vk) & 0x8000) != 0;
    return key_down;
}

const char* OverlayKeyboardHotkeyLabel(uint32_t raw_hotkey) {
    switch (static_cast<ipc::OverlayKeyboardHotkey>(raw_hotkey)) {
        case ipc::OverlayKeyboardHotkey::AltEnd:
            return "Alt+End";
        case ipc::OverlayKeyboardHotkey::AltF8:
            return "Alt+F8";
        case ipc::OverlayKeyboardHotkey::AltC:
        default:
            return "Alt+C";
    }
}

bool PollHudToggleHotkey() {
    const HWND fg = GetForegroundWindow();
    if (fg == nullptr) {
        return false;
    }

    DWORD fg_pid = 0;
    GetWindowThreadProcessId(fg, &fg_pid);
    if (fg_pid != GetCurrentProcessId()) {
        return false;
    }

    const bool alt_down = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
    const bool o_down = (GetAsyncKeyState('O') & 0x8000) != 0;
    return alt_down && o_down;
}

LRESULT CALLBACK HookedWndProc(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    if (g_menu_open_atomic.load(std::memory_order_relaxed)) {
        if (msg == WM_INPUT) {
            const bool is_unicode = g_wndproc_is_unicode.load(std::memory_order_relaxed);
            return is_unicode
                ? DefWindowProcW(hWnd, msg, wParam, lParam)
                : DefWindowProcA(hWnd, msg, wParam, lParam);
        }
        if (msg == WM_KEYDOWN && wParam == VK_ESCAPE) {
            g_close_requested_atomic.store(true, std::memory_order_relaxed);
            return 0;
        }

        {
            std::lock_guard<std::mutex> lock(g_imgui_ctx_mutex);
            if (g_imgui_ctx_ready) {
                if (ImGui_ImplWin32_WndProcHandler(hWnd, msg, wParam, lParam)) {
                    return 1;
                }
            }
        }

        const bool is_mouse_msg = (msg >= WM_MOUSEFIRST && msg <= WM_MOUSELAST) || msg == WM_SETCURSOR;
        const bool is_key_msg = (msg >= WM_KEYFIRST && msg <= WM_KEYLAST) || msg == WM_CHAR;

        if (is_mouse_msg && g_want_capture_mouse.load(std::memory_order_relaxed)) {
            return 0;
        }
        if (is_key_msg && g_want_capture_keyboard.load(std::memory_order_relaxed)) {
            return 0;
        }
    }

    WNDPROC orig = g_orig_wndproc.load(std::memory_order_acquire);
    const bool is_unicode = g_wndproc_is_unicode.load(std::memory_order_relaxed);
    if (orig == nullptr || orig == &HookedWndProc) {
        return is_unicode
            ? DefWindowProcW(hWnd, msg, wParam, lParam)
            : DefWindowProcA(hWnd, msg, wParam, lParam);
    }

    return is_unicode
        ? CallWindowProcW(orig, hWnd, msg, wParam, lParam)
        : CallWindowProcA(orig, hWnd, msg, wParam, lParam);
}

void InstallWndProcIfNeeded(HWND hwnd) {
    if (hwnd == nullptr || !IsWindow(hwnd) || hwnd == g_hwnd) {
        return;
    }

    if (g_hwnd != nullptr && IsWindow(g_hwnd)) {
        WNDPROC prev_orig = g_orig_wndproc.load(std::memory_order_acquire);
        const bool prev_unicode = g_wndproc_is_unicode.load(std::memory_order_relaxed);
        const LONG_PTR current_proc = prev_unicode
            ? GetWindowLongPtrW(g_hwnd, GWLP_WNDPROC)
            : GetWindowLongPtrA(g_hwnd, GWLP_WNDPROC);
        if (prev_orig != nullptr && current_proc == reinterpret_cast<LONG_PTR>(&HookedWndProc)) {
            if (prev_unicode) {
                SetWindowLongPtrW(g_hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(prev_orig));
            } else {
                SetWindowLongPtrA(g_hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(prev_orig));
            }
        }
    }

    const bool is_unicode = IsWindowUnicode(hwnd) != FALSE;
    const LONG_PTR existing_proc = is_unicode
        ? GetWindowLongPtrW(hwnd, GWLP_WNDPROC)
        : GetWindowLongPtrA(hwnd, GWLP_WNDPROC);

    // If HookedWndProc is already at the head of this HWND's chain, avoid re-subclassing.
    if (existing_proc == reinterpret_cast<LONG_PTR>(&HookedWndProc)) {
        g_hwnd = hwnd;
        g_wndproc_is_unicode.store(is_unicode, std::memory_order_relaxed);
        return;
    }

    // Publish existing WndProc atomically BEFORE installing HookedWndProc so the UI thread
    // can never observe a null g_orig_wndproc during the SetWindowLongPtr transition.
    g_wndproc_is_unicode.store(is_unicode, std::memory_order_relaxed);
    g_orig_wndproc.store(reinterpret_cast<WNDPROC>(existing_proc), std::memory_order_release);
    g_hwnd = hwnd;

    const LONG_PTR previous = is_unicode
        ? SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(&HookedWndProc))
        : SetWindowLongPtrA(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(&HookedWndProc));
    if (previous != 0 && previous != reinterpret_cast<LONG_PTR>(&HookedWndProc)) {
        g_orig_wndproc.store(reinterpret_cast<WNDPROC>(previous), std::memory_order_release);
    }
}

void RemoveWndProcIfInstalled() {
    if (g_hwnd == nullptr) {
        return;
    }

    WNDPROC orig = g_orig_wndproc.load(std::memory_order_acquire);
    const bool is_unicode = g_wndproc_is_unicode.load(std::memory_order_relaxed);
    if (orig != nullptr && IsWindow(g_hwnd)) {
        const LONG_PTR current_proc = is_unicode
            ? GetWindowLongPtrW(g_hwnd, GWLP_WNDPROC)
            : GetWindowLongPtrA(g_hwnd, GWLP_WNDPROC);
        if (current_proc == reinterpret_cast<LONG_PTR>(&HookedWndProc)) {
            if (is_unicode) {
                SetWindowLongPtrW(g_hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
            } else {
                SetWindowLongPtrA(g_hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
            }
            g_hwnd = nullptr;
            g_orig_wndproc.store(nullptr, std::memory_order_release);
            return;
        }
        // Another overlay (Steam/Discord/ReShade/OptiScaler) sits ahead of HookedWndProc
        // in the WndProc chain. Keep g_hwnd and g_orig_wndproc intact so HookedWndProc
        // remains a safe pass-through and never re-installs a recursive loop.
        return;
    }

    g_hwnd = nullptr;
    g_orig_wndproc.store(nullptr, std::memory_order_release);
}

void ApplyConsoleModeDarkStyle() {
    ImGuiStyle& style = ImGui::GetStyle();
    style.WindowRounding = 2.0f;
    style.ChildRounding = 2.0f;
    style.FrameRounding = 2.0f;
    style.GrabRounding = 2.0f;
    style.WindowPadding = ImVec2(12.0f, 10.0f);
    style.FramePadding = ImVec2(10.0f, 6.0f);
    style.ItemSpacing = ImVec2(8.0f, 6.0f);
    style.WindowBorderSize = 1.0f;

    ImVec4* colors = style.Colors;
    colors[ImGuiCol_WindowBg] = ImVec4(0.10f, 0.12f, 0.14f, 0.94f);
    colors[ImGuiCol_Border] = ImVec4(0.23f, 0.26f, 0.31f, 0.95f);
    colors[ImGuiCol_FrameBg] = ImVec4(0.14f, 0.16f, 0.20f, 1.00f);
    colors[ImGuiCol_FrameBgHovered] = ImVec4(0.19f, 0.24f, 0.29f, 1.00f);
    colors[ImGuiCol_Button] = ImVec4(0.16f, 0.19f, 0.23f, 1.00f);
    colors[ImGuiCol_ButtonHovered] = ImVec4(0.30f, 0.79f, 0.85f, 0.80f);
    colors[ImGuiCol_ButtonActive] = ImVec4(0.22f, 0.70f, 0.76f, 1.00f);
    colors[ImGuiCol_TitleBg] = ImVec4(0.11f, 0.18f, 0.21f, 1.00f);
    colors[ImGuiCol_TitleBgActive] = ImVec4(0.15f, 0.27f, 0.33f, 1.00f);
    colors[ImGuiCol_PlotLines] = ImVec4(0.30f, 0.79f, 0.85f, 1.00f);
    colors[ImGuiCol_Text] = ImVec4(0.93f, 0.95f, 0.96f, 1.00f);
}

void WaitForDx12Fence(UINT64 target_value) {
    if (g_dx12_fence == nullptr || g_dx12_fence_event == nullptr || target_value == 0) {
        return;
    }

    if (g_dx12_fence->GetCompletedValue() < target_value) {
        if (SUCCEEDED(g_dx12_fence->SetEventOnCompletion(target_value, g_dx12_fence_event))) {
            WaitForSingleObject(g_dx12_fence_event, 1000);
        }
    }
}

void ReleaseDx11Backbuffer() {
    if (g_dx11_rtv != nullptr) {
        g_dx11_rtv->Release();
        g_dx11_rtv = nullptr;
    }
}

void ReleaseDx12Backbuffers() {
    if (g_dx12_fence != nullptr && g_dx12_fence_last_value > 0) {
        WaitForDx12Fence(g_dx12_fence_last_value);
    }

    for (auto& frame : g_dx12_frames) {
        if (frame.backbuffer != nullptr) {
            frame.backbuffer->Release();
            frame.backbuffer = nullptr;
        }
    }

    if (g_dx12_rtv_heap != nullptr) {
        g_dx12_rtv_heap->Release();
        g_dx12_rtv_heap = nullptr;
    }
}

HGLRC DynamicWglGetCurrentContext() {
    HMODULE gl_mod = GetModuleHandleW(L"opengl32.dll");
    if (gl_mod == nullptr) {
        return nullptr;
    }
    auto fn = reinterpret_cast<WglGetCurrentContextFn>(GetProcAddress(gl_mod, "wglGetCurrentContext"));
    return fn != nullptr ? fn() : nullptr;
}

void* DynamicGlGetProc(const char* name) {
    HMODULE gl_mod = GetModuleHandleW(L"opengl32.dll");
    if (gl_mod == nullptr || name == nullptr) {
        return nullptr;
    }
    auto wgl_gpa = reinterpret_cast<WglGetProcAddressFn>(GetProcAddress(gl_mod, "wglGetProcAddress"));
    if (wgl_gpa != nullptr) {
        void* p = reinterpret_cast<void*>(wgl_gpa(name));
        if (p != nullptr &&
            p != reinterpret_cast<void*>(static_cast<intptr_t>(1)) &&
            p != reinterpret_cast<void*>(static_cast<intptr_t>(2)) &&
            p != reinterpret_cast<void*>(static_cast<intptr_t>(3)) &&
            p != reinterpret_cast<void*>(static_cast<intptr_t>(-1))) {
            return p;
        }
    }
    return reinterpret_cast<void*>(GetProcAddress(gl_mod, name));
}

PFN_vkVoidFunction VkImGuiLoader(const char* function_name, void* user_data) {
    const auto* lctx = static_cast<const VkImGuiLoaderContext*>(user_data);
    if (lctx == nullptr || function_name == nullptr) {
        return nullptr;
    }

    if (lctx->get_device_proc_addr != nullptr && lctx->device != VK_NULL_HANDLE) {
        if (PFN_vkVoidFunction fn = lctx->get_device_proc_addr(lctx->device, function_name)) {
            return fn;
        }
    }
    if (lctx->get_instance_proc_addr != nullptr && lctx->instance != VK_NULL_HANDLE) {
        if (PFN_vkVoidFunction fn = lctx->get_instance_proc_addr(lctx->instance, function_name)) {
            return fn;
        }
    }
    if (lctx->get_instance_proc_addr != nullptr) {
        return lctx->get_instance_proc_addr(VK_NULL_HANDLE, function_name);
    }
    return nullptr;
}

bool LoadVulkanDispatch(const VulkanOverlayFrameContext& ctx, VulkanDispatch& out) {
    out = {};
    if (ctx.device == VK_NULL_HANDLE ||
        ctx.get_instance_proc_addr == nullptr ||
        ctx.get_device_proc_addr == nullptr) {
        return false;
    }

    out.GetInstanceProcAddr = ctx.get_instance_proc_addr;
    out.GetDeviceProcAddr = ctx.get_device_proc_addr;

    auto load = [&ctx](const char* name) -> PFN_vkVoidFunction {
        PFN_vkVoidFunction fn = ctx.get_device_proc_addr(ctx.device, name);
        if (fn == nullptr && ctx.instance != VK_NULL_HANDLE) {
            fn = ctx.get_instance_proc_addr(ctx.instance, name);
        }
        return fn;
    };

    out.DeviceWaitIdle = reinterpret_cast<PFN_vkDeviceWaitIdle>(load("vkDeviceWaitIdle"));
    out.CreateRenderPass = reinterpret_cast<PFN_vkCreateRenderPass>(load("vkCreateRenderPass"));
    out.DestroyRenderPass = reinterpret_cast<PFN_vkDestroyRenderPass>(load("vkDestroyRenderPass"));
    out.CreateImageView = reinterpret_cast<PFN_vkCreateImageView>(load("vkCreateImageView"));
    out.DestroyImageView = reinterpret_cast<PFN_vkDestroyImageView>(load("vkDestroyImageView"));
    out.CreateFramebuffer = reinterpret_cast<PFN_vkCreateFramebuffer>(load("vkCreateFramebuffer"));
    out.DestroyFramebuffer = reinterpret_cast<PFN_vkDestroyFramebuffer>(load("vkDestroyFramebuffer"));
    out.CreateCommandPool = reinterpret_cast<PFN_vkCreateCommandPool>(load("vkCreateCommandPool"));
    out.DestroyCommandPool = reinterpret_cast<PFN_vkDestroyCommandPool>(load("vkDestroyCommandPool"));
    out.AllocateCommandBuffers = reinterpret_cast<PFN_vkAllocateCommandBuffers>(load("vkAllocateCommandBuffers"));
    out.ResetCommandBuffer = reinterpret_cast<PFN_vkResetCommandBuffer>(load("vkResetCommandBuffer"));
    out.BeginCommandBuffer = reinterpret_cast<PFN_vkBeginCommandBuffer>(load("vkBeginCommandBuffer"));
    out.EndCommandBuffer = reinterpret_cast<PFN_vkEndCommandBuffer>(load("vkEndCommandBuffer"));
    out.CmdBeginRenderPass = reinterpret_cast<PFN_vkCmdBeginRenderPass>(load("vkCmdBeginRenderPass"));
    out.CmdEndRenderPass = reinterpret_cast<PFN_vkCmdEndRenderPass>(load("vkCmdEndRenderPass"));
    out.CreateFence = reinterpret_cast<PFN_vkCreateFence>(load("vkCreateFence"));
    out.DestroyFence = reinterpret_cast<PFN_vkDestroyFence>(load("vkDestroyFence"));
    out.WaitForFences = reinterpret_cast<PFN_vkWaitForFences>(load("vkWaitForFences"));
    out.ResetFences = reinterpret_cast<PFN_vkResetFences>(load("vkResetFences"));
    out.CreateVkSemaphore = reinterpret_cast<PFN_vkCreateSemaphore>(load("vkCreateSemaphore"));
    out.DestroySemaphore = reinterpret_cast<PFN_vkDestroySemaphore>(load("vkDestroySemaphore"));
    out.QueueSubmit = reinterpret_cast<PFN_vkQueueSubmit>(load("vkQueueSubmit"));

    return out.DeviceWaitIdle != nullptr &&
           out.CreateRenderPass != nullptr &&
           out.DestroyRenderPass != nullptr &&
           out.CreateImageView != nullptr &&
           out.DestroyImageView != nullptr &&
           out.CreateFramebuffer != nullptr &&
           out.DestroyFramebuffer != nullptr &&
           out.CreateCommandPool != nullptr &&
           out.DestroyCommandPool != nullptr &&
           out.AllocateCommandBuffers != nullptr &&
           out.ResetCommandBuffer != nullptr &&
           out.BeginCommandBuffer != nullptr &&
           out.EndCommandBuffer != nullptr &&
           out.CmdBeginRenderPass != nullptr &&
           out.CmdEndRenderPass != nullptr &&
           out.CreateFence != nullptr &&
           out.DestroyFence != nullptr &&
           out.WaitForFences != nullptr &&
           out.ResetFences != nullptr &&
           out.CreateVkSemaphore != nullptr &&
           out.DestroySemaphore != nullptr &&
           out.QueueSubmit != nullptr;
}

void CleanupBackendLocked(bool remove_wndproc = false) {
    if (g_backend == BackendKind::Vulkan &&
        g_vk_device != VK_NULL_HANDLE &&
        g_vk_dispatch.DeviceWaitIdle != nullptr) {
        g_vk_dispatch.DeviceWaitIdle(g_vk_device);
    }
    if (g_backend == BackendKind::Dx12 &&
        g_dx12_fence != nullptr &&
        g_dx12_fence_last_value > 0) {
        WaitForDx12Fence(g_dx12_fence_last_value);
    }

    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        if (g_imgui_ctx_ready) {
            if (g_backend == BackendKind::Dx11) {
                ImGui_ImplDX11_Shutdown();
            } else if (g_backend == BackendKind::Dx12) {
                ImGui_ImplDX12_Shutdown();
            } else if (g_backend == BackendKind::OpenGL) {
                const HGLRC current_ctx = DynamicWglGetCurrentContext();
                if (current_ctx != nullptr && current_ctx == g_gl_context) {
                    ImGui_ImplOpenGL3_Shutdown();
                } else {
                    // Never issue glDelete* calls against a foreign OpenGL context, and clear
                    // BackendRendererUserData so ImGui::DestroyContext() does not leak or assert.
                    ImGuiIO& io = ImGui::GetIO();
                    if (io.BackendRendererUserData != nullptr) {
                        IM_FREE(io.BackendRendererUserData);
                        io.BackendRendererUserData = nullptr;
                    }
                    io.BackendRendererName = nullptr;
                    io.BackendFlags &= ~ImGuiBackendFlags_RendererHasVtxOffset;
                }
            } else if (g_backend == BackendKind::Vulkan) {
                ImGui_ImplVulkan_Shutdown();
            }
            ImGui_ImplWin32_Shutdown();
            ImGui::DestroyContext();
            g_imgui_ctx_ready = false;
        }
    }

    if (remove_wndproc) {
        RemoveWndProcIfInstalled();
    }
    SetMenuOpenAtomic(false);
    g_want_capture_mouse.store(false, std::memory_order_relaxed);
    g_want_capture_keyboard.store(false, std::memory_order_relaxed);

    ReleaseDx11Backbuffer();
    if (g_dx11_context != nullptr) {
        g_dx11_context->Release();
        g_dx11_context = nullptr;
    }
    if (g_dx11_device != nullptr) {
        g_dx11_device->Release();
        g_dx11_device = nullptr;
    }

    ReleaseDx12Backbuffers();
    for (auto& frame : g_dx12_frames) {
        if (frame.cmd_alloc != nullptr) {
            frame.cmd_alloc->Release();
            frame.cmd_alloc = nullptr;
        }
    }
    g_dx12_frames.clear();

    if (g_dx12_cmd_list != nullptr) {
        g_dx12_cmd_list->Release();
        g_dx12_cmd_list = nullptr;
    }
    if (g_dx12_srv_heap != nullptr) {
        g_dx12_srv_heap->Release();
        g_dx12_srv_heap = nullptr;
    }
    if (g_dx12_fence != nullptr) {
        g_dx12_fence->Release();
        g_dx12_fence = nullptr;
    }
    if (g_dx12_fence_event != nullptr) {
        CloseHandle(g_dx12_fence_event);
        g_dx12_fence_event = nullptr;
    }
    if (g_dx12_device != nullptr) {
        g_dx12_device->Release();
        g_dx12_device = nullptr;
    }

    g_dx12_active_queue = nullptr;
    g_dx12_fence_last_value = 0;
    g_dx12_rtv_format = DXGI_FORMAT_UNKNOWN;
    g_dx12_buffer_count = 0;

    g_gl_context = nullptr;
    g_gl_hwnd = nullptr;
    g_gl_get_integerv = nullptr;
    g_gl_bind_framebuffer = nullptr;

    if (g_vk_device != VK_NULL_HANDLE) {
        for (auto& slot : g_vk_frames) {
            if (slot.framebuffer != VK_NULL_HANDLE && g_vk_dispatch.DestroyFramebuffer != nullptr) {
                g_vk_dispatch.DestroyFramebuffer(g_vk_device, slot.framebuffer, nullptr);
            }
            if (slot.image_view != VK_NULL_HANDLE && g_vk_dispatch.DestroyImageView != nullptr) {
                g_vk_dispatch.DestroyImageView(g_vk_device, slot.image_view, nullptr);
            }
            if (slot.cmd_pool != VK_NULL_HANDLE && g_vk_dispatch.DestroyCommandPool != nullptr) {
                g_vk_dispatch.DestroyCommandPool(g_vk_device, slot.cmd_pool, nullptr);
            }
            if (slot.fence != VK_NULL_HANDLE && g_vk_dispatch.DestroyFence != nullptr) {
                g_vk_dispatch.DestroyFence(g_vk_device, slot.fence, nullptr);
            }
            if (slot.semaphore != VK_NULL_HANDLE && g_vk_dispatch.DestroySemaphore != nullptr) {
                g_vk_dispatch.DestroySemaphore(g_vk_device, slot.semaphore, nullptr);
            }
        }
        if (g_vk_render_pass != VK_NULL_HANDLE && g_vk_dispatch.DestroyRenderPass != nullptr) {
            g_vk_dispatch.DestroyRenderPass(g_vk_device, g_vk_render_pass, nullptr);
        }
    }
    g_vk_frames.clear();
    g_vk_render_pass = VK_NULL_HANDLE;
    g_vk_instance = VK_NULL_HANDLE;
    g_vk_physical_device = VK_NULL_HANDLE;
    g_vk_device = VK_NULL_HANDLE;
    g_vk_queue = VK_NULL_HANDLE;
    g_vk_queue_family = 0;
    g_vk_api_version = VK_API_VERSION_1_0;
    g_vk_swapchain = VK_NULL_HANDLE;
    g_vk_hwnd = nullptr;
    g_vk_format = VK_FORMAT_UNDEFINED;
    g_vk_extent = {};
    g_vk_dispatch = {};

    g_backend = BackendKind::None;
}

bool EnsureDx11Ready(IDXGISwapChain* swap_chain) {
    ID3D11Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        return false;
    }

    if (g_backend == BackendKind::Dx11 && g_dx11_device != dev) {
        dev->Release();
        CleanupBackendLocked();
        if (FAILED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
            return false;
        }
    } else if (g_backend != BackendKind::None && g_backend != BackendKind::Dx11) {
        dev->Release();
        CleanupBackendLocked();
        if (FAILED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
            return false;
        }
    }

    if (g_backend == BackendKind::None) {
        DXGI_SWAP_CHAIN_DESC desc{};
        if (FAILED(swap_chain->GetDesc(&desc)) || desc.OutputWindow == nullptr) {
            dev->Release();
            return false;
        }

        ID3D11DeviceContext* ctx = nullptr;
        dev->GetImmediateContext(&ctx);
        if (ctx == nullptr) {
            dev->Release();
            return false;
        }

        g_dx11_device = dev;
        g_dx11_context = ctx;
        g_backend = BackendKind::Dx11;

        InstallWndProcIfNeeded(desc.OutputWindow);

        bool init_ok = false;
        {
            std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
            IMGUI_CHECKVERSION();
            ImGui::CreateContext();
            ImGuiIO& io = ImGui::GetIO();
            io.IniFilename = nullptr;
            io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;
            ApplyConsoleModeDarkStyle();

            if (ImGui_ImplWin32_Init(desc.OutputWindow) && ImGui_ImplDX11_Init(g_dx11_device, g_dx11_context)) {
                g_imgui_ctx_ready = true;
                init_ok = true;
            }
        }
        if (!init_ok) {
            CleanupBackendLocked();
            return false;
        }
    } else {
        dev->Release();
    }

    if (g_dx11_rtv == nullptr) {
        ID3D11Texture2D* backbuffer = nullptr;
        if (SUCCEEDED(swap_chain->GetBuffer(0, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&backbuffer))) &&
            backbuffer != nullptr) {
            g_dx11_device->CreateRenderTargetView(backbuffer, nullptr, &g_dx11_rtv);
            backbuffer->Release();
        }
    }

    return g_dx11_rtv != nullptr;
}

bool EnsureDx12Ready(IDXGISwapChain* swap_chain, ScopedDx12QueueRef& out_queue) {
    out_queue.Reset();

    ID3D12Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        return false;
    }

    out_queue.Reset(dxgi_hook::ResolveD3D12CommandQueue(swap_chain, dev));
    ID3D12CommandQueue* queue = out_queue.Get();
    if (queue == nullptr) {
        dev->Release();
        return false;
    }

    DXGI_SWAP_CHAIN_DESC desc{};
    if (FAILED(swap_chain->GetDesc(&desc)) || desc.OutputWindow == nullptr || desc.BufferCount == 0) {
        dev->Release();
        return false;
    }

    if (g_backend != BackendKind::None &&
        (g_backend != BackendKind::Dx12 ||
         g_dx12_device != dev ||
         g_dx12_active_queue != queue ||
         g_dx12_rtv_format != desc.BufferDesc.Format ||
         g_dx12_buffer_count != desc.BufferCount)) {
        dev->Release();
        CleanupBackendLocked();
        if (FAILED(swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
            return false;
        }
    }

    if (g_backend == BackendKind::None) {
        g_dx12_device = dev;
        g_dx12_active_queue = queue;
        g_dx12_rtv_format = desc.BufferDesc.Format;
        g_dx12_buffer_count = desc.BufferCount;
        g_backend = BackendKind::Dx12;

        D3D12_DESCRIPTOR_HEAP_DESC srv_desc{};
        srv_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        srv_desc.NumDescriptors = static_cast<UINT>(SrvHeapAllocator::kCapacity);
        srv_desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        if (FAILED(g_dx12_device->CreateDescriptorHeap(&srv_desc, __uuidof(ID3D12DescriptorHeap), reinterpret_cast<void**>(&g_dx12_srv_heap)))) {
            CleanupBackendLocked();
            return false;
        }
        g_srv_allocator.Init(g_dx12_device, g_dx12_srv_heap);

        if (FAILED(g_dx12_device->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence), reinterpret_cast<void**>(&g_dx12_fence)))) {
            CleanupBackendLocked();
            return false;
        }
        g_dx12_fence_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (g_dx12_fence_event == nullptr) {
            CleanupBackendLocked();
            return false;
        }

        g_dx12_frames.resize(desc.BufferCount);
        for (UINT i = 0; i < desc.BufferCount; ++i) {
            if (FAILED(g_dx12_device->CreateCommandAllocator(
                    D3D12_COMMAND_LIST_TYPE_DIRECT,
                    __uuidof(ID3D12CommandAllocator),
                    reinterpret_cast<void**>(&g_dx12_frames[i].cmd_alloc)))) {
                CleanupBackendLocked();
                return false;
            }
        }

        if (FAILED(g_dx12_device->CreateCommandList(
                0,
                D3D12_COMMAND_LIST_TYPE_DIRECT,
                g_dx12_frames[0].cmd_alloc,
                nullptr,
                __uuidof(ID3D12GraphicsCommandList),
                reinterpret_cast<void**>(&g_dx12_cmd_list)))) {
            CleanupBackendLocked();
            return false;
        }
        g_dx12_cmd_list->Close();

        InstallWndProcIfNeeded(desc.OutputWindow);

        bool init_ok = false;
        {
            std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
            IMGUI_CHECKVERSION();
            ImGui::CreateContext();
            ImGuiIO& io = ImGui::GetIO();
            io.IniFilename = nullptr;
            io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;
            ApplyConsoleModeDarkStyle();

            if (ImGui_ImplWin32_Init(desc.OutputWindow)) {
                ImGui_ImplDX12_InitInfo init_info{};
                init_info.Device = g_dx12_device;
                init_info.CommandQueue = queue;
                init_info.NumFramesInFlight = static_cast<int>(desc.BufferCount);
                init_info.RTVFormat = desc.BufferDesc.Format;
                init_info.DSVFormat = DXGI_FORMAT_UNKNOWN;
                init_info.UserData = &g_srv_allocator;
                init_info.SrvDescriptorHeap = g_dx12_srv_heap;
                init_info.SrvDescriptorAllocFn = [](
                    ImGui_ImplDX12_InitInfo* info,
                    D3D12_CPU_DESCRIPTOR_HANDLE* out_cpu,
                    D3D12_GPU_DESCRIPTOR_HANDLE* out_gpu) {
                    static_cast<SrvHeapAllocator*>(info->UserData)->Alloc(out_cpu, out_gpu);
                };
                init_info.SrvDescriptorFreeFn = [](
                    ImGui_ImplDX12_InitInfo* info,
                    D3D12_CPU_DESCRIPTOR_HANDLE cpu,
                    D3D12_GPU_DESCRIPTOR_HANDLE gpu) {
                    static_cast<SrvHeapAllocator*>(info->UserData)->Free(cpu, gpu);
                };

                dxgi_hook::ScopedInternalDx12ExecuteGuard exec_guard;
                if (ImGui_ImplDX12_Init(&init_info)) {
                    g_imgui_ctx_ready = true;
                    init_ok = true;
                }
            }
        }
        if (!init_ok) {
            CleanupBackendLocked();
            return false;
        }
    } else {
        dev->Release();
    }

    if (g_dx12_rtv_heap == nullptr) {
        if (g_dx12_frames.size() != desc.BufferCount) {
            for (auto& frame : g_dx12_frames) {
                if (frame.cmd_alloc != nullptr) frame.cmd_alloc->Release();
            }
            g_dx12_frames.assign(desc.BufferCount, Dx12FrameContext{});
            for (UINT i = 0; i < desc.BufferCount; ++i) {
                if (FAILED(g_dx12_device->CreateCommandAllocator(
                        D3D12_COMMAND_LIST_TYPE_DIRECT,
                        __uuidof(ID3D12CommandAllocator),
                        reinterpret_cast<void**>(&g_dx12_frames[i].cmd_alloc)))) {
                    return false;
                }
            }
        }

        D3D12_DESCRIPTOR_HEAP_DESC rtv_desc{};
        rtv_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        rtv_desc.NumDescriptors = desc.BufferCount;
        rtv_desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE;
        if (FAILED(g_dx12_device->CreateDescriptorHeap(&rtv_desc, __uuidof(ID3D12DescriptorHeap), reinterpret_cast<void**>(&g_dx12_rtv_heap)))) {
            return false;
        }

        const UINT rtv_inc = g_dx12_device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
        D3D12_CPU_DESCRIPTOR_HANDLE rtv_handle = g_dx12_rtv_heap->GetCPUDescriptorHandleForHeapStart();

        for (UINT i = 0; i < desc.BufferCount; ++i) {
            g_dx12_frames[i].rtv = rtv_handle;
            if (SUCCEEDED(swap_chain->GetBuffer(i, __uuidof(ID3D12Resource), reinterpret_cast<void**>(&g_dx12_frames[i].backbuffer))) &&
                g_dx12_frames[i].backbuffer != nullptr) {
                g_dx12_device->CreateRenderTargetView(g_dx12_frames[i].backbuffer, nullptr, rtv_handle);
            }
            rtv_handle.ptr += rtv_inc;
        }
    }

    return g_dx12_rtv_heap != nullptr && !g_dx12_frames.empty();
}

const char* ApiDisplayName(ipc::GraphicsApi api) {
    switch (api) {
        case ipc::GraphicsApi::DirectX11: return "DX11";
        case ipc::GraphicsApi::DirectX12: return "DX12";
        case ipc::GraphicsApi::Vulkan: return "Vulkan";
        case ipc::GraphicsApi::OpenGL: return "OpenGL";
        default: return "DXGI";
    }
}

void DrawPresetButton(
    const char* label,
    uint32_t fps_num,
    uint32_t fps_den,
    OverlayState& state,
    bool& config_changed) {
    const bool selected = (state.TargetFpsNum() == fps_num && state.TargetFpsDen() == fps_den);
    if (selected) {
        ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(0.23f, 0.51f, 0.96f, 1.00f));
    }
    if (ImGui::Button(label)) {
        state.ApplyPresetFps(fps_num, fps_den);
        config_changed = true;
    }
    if (selected) {
        ImGui::PopStyleColor();
    }
}

void DrawPacingButton(
    const char* label,
    ipc::PacingMode mode,
    OverlayState& state,
    bool& config_changed) {
    const bool selected = (state.PacingMode() == mode);
    if (selected) {
        ImGui::PushStyleColor(ImGuiCol_Button, ImVec4(0.06f, 0.73f, 0.51f, 0.90f));
    }
    if (ImGui::Button(label)) {
        state.SetPacingMode(mode);
        config_changed = true;
    }
    if (selected) {
        ImGui::PopStyleColor();
    }
}

ImVec4 StabilityVerdictColor(ipc::StabilityVerdictCode code) {
    switch (code) {
        case ipc::StabilityVerdictCode::Stable:
            return ImVec4(0.06f, 0.78f, 0.51f, 1.00f);
        case ipc::StabilityVerdictCode::PacingJitter:
        case ipc::StabilityVerdictCode::ScanoutCadenceDrift:
            return ImVec4(0.96f, 0.62f, 0.04f, 1.00f);
        case ipc::StabilityVerdictCode::GpuBound:
        case ipc::StabilityVerdictCode::CpuBound:
        case ipc::StabilityVerdictCode::BackgroundInterference:
        case ipc::StabilityVerdictCode::MemoryOrPagingHitch:
            return ImVec4(0.94f, 0.30f, 0.30f, 1.00f);
        case ipc::StabilityVerdictCode::Unknown:
        default:
            return ImVec4(0.65f, 0.70f, 0.78f, 1.00f);
    }
}

void FormatStabilityBoostSummary(uint32_t stability_flags, char* out_buf, size_t out_size) {
    if (out_buf == nullptr || out_size == 0) {
        return;
    }

    out_buf[0] = '\0';
    size_t offset = 0;
    auto append_tag = [&](const char* tag) {
        if (offset >= out_size) {
            return;
        }
        const int written = std::snprintf(
            out_buf + offset,
            out_size - offset,
            "%s%s",
            offset > 0 ? " " : "",
            tag);
        if (written > 0) {
            const size_t remaining = out_size - offset;
            const size_t step = static_cast<size_t>(written);
            offset += (step < remaining) ? step : remaining;
        }
    };

    if ((stability_flags & ipc::StabilityFlagCpuAffinityOptimized) != 0u) append_tag("[P-Cores]");
    if ((stability_flags & ipc::StabilityFlagProcessPriorityBoosted) != 0u) append_tag("[Prio+]");
    if ((stability_flags & ipc::StabilityFlagEcoQosDisabled) != 0u) append_tag("[NoEco]");
    if ((stability_flags & ipc::StabilityFlagAutoTierSteppedDown) != 0u) append_tag("[Auto-Tier]");
}

void DrawOverlayUi(
    ipc::GraphicsApi api,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed) {
    std::array<float, OverlayState::kHistoryCapacity> history{};
    const size_t history_count = state.CopyHistoryOrdered(history.data(), history.size());
    const float live_fps = static_cast<float>(telemetry.avg_fps_x100) / 100.0f;
    const float live_ms = static_cast<float>(telemetry.last_frametime_us) / 1000.0f;
    const float one_pct_low = static_cast<float>(telemetry.one_percent_low_x100) / 100.0f;
    const uint64_t work_us = telemetry.avg_work_time_us > 0
        ? telemetry.avg_work_time_us
        : telemetry.last_work_time_us;
    const float work_ms = static_cast<float>(work_us) / 1000.0f;
    const float headroom_pct = static_cast<float>(telemetry.headroom_percent_x10) / 10.0f;
    const float jitter_ms = static_cast<float>(telemetry.frametime_jitter_us) / 1000.0f;

    const StabilityOverlaySnapshot& stab = state.Stability();
    const char* verdict_label = OverlayState::VerdictLabel(stab.verdict);
    const ImVec4 verdict_color = StabilityVerdictColor(stab.verdict);
    char boost_summary[64]{};
    FormatStabilityBoostSummary(stab.stability_flags, boost_summary, sizeof(boost_summary));

    const double target_eff = (state.TargetFpsNum() > 0 && state.TargetFpsDen() > 0)
        ? static_cast<double>(state.TargetFpsNum()) / static_cast<double>(state.TargetFpsDen())
        : 0.0;

    // 1. Top-Left Performance HUD (click-through)
    if (state.HudMode() != ipc::OverlayHudMode::Hidden) {
        ImGui::SetNextWindowPos(ImVec2(14.0f, 14.0f), ImGuiCond_Always);
        ImGui::SetNextWindowBgAlpha(0.75f);
        constexpr ImGuiWindowFlags kHudFlags =
            ImGuiWindowFlags_NoDecoration |
            ImGuiWindowFlags_AlwaysAutoResize |
            ImGuiWindowFlags_NoSavedSettings |
            ImGuiWindowFlags_NoFocusOnAppearing |
            ImGuiWindowFlags_NoNav |
            ImGuiWindowFlags_NoInputs;

        if (ImGui::Begin("##ConsoleModeHud", nullptr, kHudFlags)) {
            if (target_eff > 0.0) {
                ImGui::Text("Cadence | %s | %.1f FPS (Cap %.1f) | %.2f ms",
                    ApiDisplayName(api),
                    live_fps,
                    target_eff,
                    live_ms);
            } else {
                ImGui::Text("Cadence | %s | %.1f FPS (Uncapped) | %.2f ms",
                    ApiDisplayName(api),
                    live_fps,
                    live_ms);
            }

            if (target_eff > 0.0) {
                ImGui::Text("1%% Low: %.1f | Work: %.1f ms (%.0f%% free) | ",
                    one_pct_low,
                    work_ms,
                    headroom_pct);
            } else {
                ImGui::Text("1%% Low: %.1f | Work: %.1f ms | ",
                    one_pct_low,
                    work_ms);
            }
            ImGui::SameLine(0.0f, 0.0f);
            ImGui::TextColored(verdict_color, "%s", verdict_label);
            if (stab.culprit[0] != '\0') {
                ImGui::SameLine();
                ImGui::TextColored(verdict_color, "(%s)", stab.culprit);
            }

            if (history_count > 1) {
                const float plot_height = (state.HudMode() == ipc::OverlayHudMode::Graph) ? 54.0f : 26.0f;
                ImGui::PlotLines(
                    "##HudPlot",
                    history.data(),
                    static_cast<int>(history_count),
                    0,
                    nullptr,
                    0.0f,
                    50.0f,
                    ImVec2(270.0f, plot_height));
            }

            if (state.HudMode() == ipc::OverlayHudMode::Graph) {
                ImGui::Text("Avg: %.2f ms  |  P99: %.2f ms  |  Max: %.2f ms",
                    state.AvgMs(),
                    state.P99Ms(),
                    state.MaxMs());
                ImGui::Text("Hitches: %u  |  Overruns: %u  |  Jitter: %.1f ms",
                    telemetry.hitch_count,
                    telemetry.budget_overrun_count,
                    jitter_ms);
                const float scanout_jitter_ms = static_cast<float>(telemetry.scanout_jitter_us) / 1000.0f;
                const bool gpu_paced = (active_flags & ipc::FlagGpuFencePacing) != 0u;
                char sync_buf[24]{};
                if (telemetry.active_sync_interval == 0u) {
                    std::snprintf(sync_buf, sizeof(sync_buf), "VRR");
                } else {
                    std::snprintf(sync_buf, sizeof(sync_buf), "Sync %u", telemetry.active_sync_interval);
                }
                ImGui::Text("Scanout: %.1f ms  |  %s  |  Pace: %s",
                    scanout_jitter_ms,
                    sync_buf,
                    gpu_paced ? "GPU" : "CPU");
                if (boost_summary[0] != '\0') {
                    ImGui::Text("Boosts: %s", boost_summary);
                }
            }
        }
        ImGui::End();
    }

    // 2. Right-Side Quick Access Menu
    if (state.IsMenuOpen()) {
        const ImGuiViewport* viewport = ImGui::GetMainViewport();
        const float win_width = 330.0f;
        ImGui::SetNextWindowPos(
            ImVec2(viewport->WorkPos.x + viewport->WorkSize.x - win_width - 18.0f, viewport->WorkPos.y + 18.0f),
            ImGuiCond_Always);
        ImGui::SetNextWindowSize(ImVec2(win_width, 0.0f), ImGuiCond_Always);

        constexpr ImGuiWindowFlags kMenuFlags =
            ImGuiWindowFlags_NoCollapse |
            ImGuiWindowFlags_NoResize |
            ImGuiWindowFlags_NoSavedSettings;

        const bool ps_glyphs = hook_runtime::UsePlayStationGlyphs();
        const char* chord_label = OverlayChordLabel(hook_runtime::OverlayChordPreset(), ps_glyphs);
        const char* hotkey_label = OverlayKeyboardHotkeyLabel(hook_runtime::OverlayKeyboardHotkey());
        char menu_title[96]{};
        std::snprintf(menu_title, sizeof(menu_title), "Cadence  [%s | %s]###CadenceMenu", chord_label, hotkey_label);
        if (ImGui::Begin(menu_title, nullptr, kMenuFlags)) {
            ImGui::Text("API: %s   |   %.1f FPS   |   %.2f ms", ApiDisplayName(api), live_fps, live_ms);
            ImGui::Text("Avg: %.2f ms   P99: %.2f ms   Max: %.2f ms",
                state.AvgMs(),
                state.P99Ms(),
                state.MaxMs());

            if (history_count > 1) {
                ImGui::PlotLines(
                    "##MenuPlot",
                    history.data(),
                    static_cast<int>(history_count),
                    0,
                    nullptr,
                    0.0f,
                    50.0f,
                    ImVec2(-1.0f, 64.0f));
            }

            ImGui::Separator();
            ImGui::TextUnformatted("Target Frame Rate");
            DrawPresetButton("60 FPS", 60u, 1u, state, out_config_changed);
            ImGui::SameLine();
            DrawPresetButton("40 FPS", 40u, 1u, state, out_config_changed);
            ImGui::SameLine();
            DrawPresetButton("30 FPS", 30u, 1u, state, out_config_changed);
            ImGui::SameLine();
            DrawPresetButton("Uncapped", 0u, 1u, state, out_config_changed);

            if (ImGui::Button("Custom -1")) {
                state.AdjustCustomFps(-1);
                out_config_changed = true;
            }
            ImGui::SameLine();
            ImGui::Text(" %d FPS ", state.CustomFps());
            ImGui::SameLine();
            if (ImGui::Button("Custom +1")) {
                state.AdjustCustomFps(1);
                out_config_changed = true;
            }

            ImGui::Separator();
            ImGui::TextUnformatted("Frame Limiter Style");
            DrawPacingButton("Balanced", ipc::PacingMode::HybridWait, state, out_config_changed);
            ImGui::SameLine();
            DrawPacingButton("Low-Latency", ipc::PacingMode::WaitableSwapChain, state, out_config_changed);
            ImGui::SameLine();
            DrawPacingButton("Max Smooth", ipc::PacingMode::BusyWait, state, out_config_changed);

            ImGui::Separator();
            ImGui::TextUnformatted("Performance Bar");
            if (ImGui::Button("Compact")) { state.SetHudMode(ipc::OverlayHudMode::Mini); }
            ImGui::SameLine();
            if (ImGui::Button("Graph")) { state.SetHudMode(ipc::OverlayHudMode::Graph); }
            ImGui::SameLine();
            if (ImGui::Button("Hidden")) { state.SetHudMode(ipc::OverlayHudMode::Hidden); }

            ImGui::Separator();
            const bool has_flip = (active_flags & ipc::FlagForceFlipModel) != 0u;
            const bool has_tearing = (active_flags & ipc::FlagAllowTearing) != 0u;
            ImGui::Text("Display Sync: %s  |  Tearing: %s",
                has_flip ? "Flip Model" : "Default",
                has_tearing ? "On" : "Off");

            ImGui::Separator();
            ImGui::TextUnformatted("Stability Guard");
            if (target_eff > 0.0) {
                ImGui::Text("Work: %.1f ms (%.0f%% free)  |  1%% Low: %.1f FPS",
                    work_ms,
                    headroom_pct,
                    one_pct_low);
            } else {
                ImGui::Text("Work: %.1f ms  |  1%% Low: %.1f FPS", work_ms, one_pct_low);
            }
            ImGui::Text("Hitches: %u  |  Overruns: %u  |  Jitter: %.1f ms",
                telemetry.hitch_count,
                telemetry.budget_overrun_count,
                jitter_ms);
            ImGui::Text("Scanout: %.1f ms  |  Judder: %u  |  GPU Wait: %.1f ms",
                static_cast<float>(telemetry.scanout_jitter_us) / 1000.0f,
                telemetry.scanout_judder_count,
                static_cast<float>(telemetry.gpu_wait_time_us) / 1000.0f);
            ImGui::TextUnformatted("Diagnosis: ");
            ImGui::SameLine(0.0f, 0.0f);
            ImGui::TextColored(verdict_color, "%s", verdict_label);
            if (stab.culprit[0] != '\0') {
                ImGui::TextColored(verdict_color, "Interference: %s", stab.culprit);
            }
            if (boost_summary[0] != '\0') {
                ImGui::Text("Active Boosts: %s", boost_summary);
            }
            if (stab.recommended_fps > 0u) {
                const double fps_diff = target_eff - static_cast<double>(stab.recommended_fps);
                if (target_eff <= 0.0 || fps_diff > 0.5 || fps_diff < -0.5) {
                    char rec_label[64]{};
                    std::snprintf(rec_label, sizeof(rec_label), "Apply Recommended (%u FPS)", stab.recommended_fps);
                    if (ImGui::Button(rec_label, ImVec2(-1.0f, 0.0f))) {
                        state.ApplyPresetFps(stab.recommended_fps, 1u);
                        out_config_changed = true;
                    }
                }
            }

            if (ImGui::Button("Hide Overlay (Alt+O)", ImVec2(-1.0f, 0.0f))) {
                state.SetMenuOpen(false);
                state.SetHudMode(ipc::OverlayHudMode::Hidden);
            }
            if (ImGui::Button("Close Menu (Esc)", ImVec2(-1.0f, 0.0f))) {
                state.SetMenuOpen(false);
            }
            ImGui::TextDisabled("%s Select  |  %s Close  |  Alt+O Hide",
                ps_glyphs ? "Cross" : "A",
                ps_glyphs ? "Circle" : "B");
        }
        ImGui::End();
    }
}

bool PollOverlayInputAndCheckVisibility(OverlayState& state, bool& out_menu_open) {
    if (g_close_requested_atomic.exchange(false, std::memory_order_relaxed)) {
        state.SetMenuOpen(false);
    }

    const bool hotkey_down = PollKeyboardHotkey();
    const bool chord_down = PollControllerChord();
    state.UpdateToggleInputs(hotkey_down, chord_down);
    state.UpdateHudToggleInput(PollHudToggleHotkey());

    out_menu_open = state.IsMenuOpen();
    SetMenuOpenAtomic(out_menu_open);

    if (!out_menu_open && state.HudMode() == ipc::OverlayHudMode::Hidden) {
        g_want_capture_mouse.store(false, std::memory_order_relaxed);
        g_want_capture_keyboard.store(false, std::memory_order_relaxed);
        return false;
    }

    return true;
}

bool EnsureOpenGLReady(HWND hwnd, HGLRC hglrc) {
    if (hwnd == nullptr || hglrc == nullptr || hglrc == g_gl_failed_context) {
        return false;
    }

    if (g_backend == BackendKind::OpenGL && g_gl_context == hglrc && g_gl_hwnd == hwnd) {
        return true;
    }

    if (g_backend != BackendKind::None) {
        CleanupBackendLocked();
    }

    g_gl_context = hglrc;
    g_gl_hwnd = hwnd;
    g_gl_get_integerv = reinterpret_cast<GlGetIntegervFn>(DynamicGlGetProc("glGetIntegerv"));
    g_gl_bind_framebuffer = reinterpret_cast<GlBindFramebufferFn>(DynamicGlGetProc("glBindFramebuffer"));
    g_backend = BackendKind::OpenGL;

    InstallWndProcIfNeeded(hwnd);

    bool init_ok = false;
    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        IMGUI_CHECKVERSION();
        ImGui::CreateContext();
        ImGuiIO& io = ImGui::GetIO();
        io.IniFilename = nullptr;
        io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;
        ApplyConsoleModeDarkStyle();

        if (ImGui_ImplWin32_Init(hwnd) && ImGui_ImplOpenGL3_Init(nullptr)) {
            g_imgui_ctx_ready = true;
            init_ok = true;
        }
    }

    if (!init_ok) {
        CleanupBackendLocked();
        g_gl_failed_context = hglrc;
        return false;
    }

    return true;
}

bool EnsureVulkanReady(const VulkanOverlayFrameContext& ctx) {
    if (ctx.instance == VK_NULL_HANDLE ||
        ctx.physical_device == VK_NULL_HANDLE ||
        ctx.device == VK_NULL_HANDLE ||
        ctx.queue == VK_NULL_HANDLE ||
        ctx.swapchain == VK_NULL_HANDLE ||
        ctx.hwnd == nullptr ||
        ctx.images == nullptr ||
        ctx.image_count == 0u ||
        ctx.extent.width == 0u ||
        ctx.extent.height == 0u ||
        ctx.get_instance_proc_addr == nullptr ||
        ctx.get_device_proc_addr == nullptr ||
        ctx.swapchain == g_vk_failed_swapchain) {
        return false;
    }

    if (g_backend == BackendKind::Vulkan &&
        g_vk_device == ctx.device &&
        g_vk_swapchain == ctx.swapchain &&
        g_vk_hwnd == ctx.hwnd &&
        g_vk_format == ctx.image_format &&
        g_vk_extent.width == ctx.extent.width &&
        g_vk_extent.height == ctx.extent.height &&
        g_vk_frames.size() == ctx.image_count &&
        g_vk_render_pass != VK_NULL_HANDLE) {
        g_vk_queue = ctx.queue;
        return true;
    }

    if (g_backend != BackendKind::None) {
        CleanupBackendLocked();
    }

    if (!LoadVulkanDispatch(ctx, g_vk_dispatch)) {
        g_vk_failed_swapchain = ctx.swapchain;
        return false;
    }

    g_vk_instance = ctx.instance;
    g_vk_physical_device = ctx.physical_device;
    g_vk_device = ctx.device;
    g_vk_queue = ctx.queue;
    g_vk_queue_family = ctx.queue_family_index;
    g_vk_api_version = ctx.api_version != 0u ? ctx.api_version : VK_API_VERSION_1_0;
    g_vk_swapchain = ctx.swapchain;
    g_vk_hwnd = ctx.hwnd;
    g_vk_format = ctx.image_format;
    g_vk_extent = ctx.extent;
    g_backend = BackendKind::Vulkan;

    VkAttachmentDescription attachment{};
    attachment.format = g_vk_format;
    attachment.samples = VK_SAMPLE_COUNT_1_BIT;
    attachment.loadOp = VK_ATTACHMENT_LOAD_OP_LOAD;
    attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    attachment.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    attachment.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    attachment.initialLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    attachment.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;

    VkAttachmentReference color_ref{};
    color_ref.attachment = 0;
    color_ref.layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    VkSubpassDescription subpass{};
    subpass.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    subpass.colorAttachmentCount = 1;
    subpass.pColorAttachments = &color_ref;

    VkSubpassDependency dependency{};
    dependency.srcSubpass = VK_SUBPASS_EXTERNAL;
    dependency.dstSubpass = 0;
    dependency.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dependency.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dependency.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    dependency.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    VkRenderPassCreateInfo rp_info{};
    rp_info.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO;
    rp_info.attachmentCount = 1;
    rp_info.pAttachments = &attachment;
    rp_info.subpassCount = 1;
    rp_info.pSubpasses = &subpass;
    rp_info.dependencyCount = 1;
    rp_info.pDependencies = &dependency;

    if (g_vk_dispatch.CreateRenderPass(g_vk_device, &rp_info, nullptr, &g_vk_render_pass) != VK_SUCCESS ||
        g_vk_render_pass == VK_NULL_HANDLE) {
        const VkSwapchainKHR failed = ctx.swapchain;
        CleanupBackendLocked();
        g_vk_failed_swapchain = failed;
        return false;
    }

    g_vk_frames.resize(ctx.image_count);
    for (uint32_t i = 0; i < ctx.image_count; ++i) {
        VulkanFrameSlot& slot = g_vk_frames[i];

        VkImageViewCreateInfo view_info{};
        view_info.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        view_info.image = ctx.images[i];
        view_info.viewType = VK_IMAGE_VIEW_TYPE_2D;
        view_info.format = g_vk_format;
        view_info.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        view_info.subresourceRange.baseMipLevel = 0;
        view_info.subresourceRange.levelCount = 1;
        view_info.subresourceRange.baseArrayLayer = 0;
        view_info.subresourceRange.layerCount = 1;
        if (g_vk_dispatch.CreateImageView(g_vk_device, &view_info, nullptr, &slot.image_view) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }

        VkFramebufferCreateInfo fb_info{};
        fb_info.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO;
        fb_info.renderPass = g_vk_render_pass;
        fb_info.attachmentCount = 1;
        fb_info.pAttachments = &slot.image_view;
        fb_info.width = g_vk_extent.width;
        fb_info.height = g_vk_extent.height;
        fb_info.layers = 1;
        if (g_vk_dispatch.CreateFramebuffer(g_vk_device, &fb_info, nullptr, &slot.framebuffer) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }

        VkCommandPoolCreateInfo cp_info{};
        cp_info.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
        cp_info.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        cp_info.queueFamilyIndex = g_vk_queue_family;
        if (g_vk_dispatch.CreateCommandPool(g_vk_device, &cp_info, nullptr, &slot.cmd_pool) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }

        VkCommandBufferAllocateInfo cb_info{};
        cb_info.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
        cb_info.commandPool = slot.cmd_pool;
        cb_info.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        cb_info.commandBufferCount = 1;
        if (g_vk_dispatch.AllocateCommandBuffers(g_vk_device, &cb_info, &slot.cmd_buf) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }

        VkFenceCreateInfo fence_info{};
        fence_info.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
        fence_info.flags = VK_FENCE_CREATE_SIGNALED_BIT;
        if (g_vk_dispatch.CreateFence(g_vk_device, &fence_info, nullptr, &slot.fence) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }

        VkSemaphoreCreateInfo sem_info{};
        sem_info.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO;
        if (g_vk_dispatch.CreateVkSemaphore(g_vk_device, &sem_info, nullptr, &slot.semaphore) != VK_SUCCESS) {
            const VkSwapchainKHR failed = ctx.swapchain;
            CleanupBackendLocked();
            g_vk_failed_swapchain = failed;
            return false;
        }
    }

    InstallWndProcIfNeeded(ctx.hwnd);

    bool init_ok = false;
    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        IMGUI_CHECKVERSION();
        ImGui::CreateContext();
        ImGuiIO& io = ImGui::GetIO();
        io.IniFilename = nullptr;
        io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;
        ApplyConsoleModeDarkStyle();

        VkImGuiLoaderContext loader_ctx{};
        loader_ctx.instance = g_vk_instance;
        loader_ctx.device = g_vk_device;
        loader_ctx.get_instance_proc_addr = g_vk_dispatch.GetInstanceProcAddr;
        loader_ctx.get_device_proc_addr = g_vk_dispatch.GetDeviceProcAddr;

        if (ImGui_ImplWin32_Init(ctx.hwnd) &&
            ImGui_ImplVulkan_LoadFunctions(g_vk_api_version, &VkImGuiLoader, &loader_ctx)) {
            ImGui_ImplVulkan_InitInfo init_info{};
            init_info.ApiVersion = g_vk_api_version;
            init_info.Instance = g_vk_instance;
            init_info.PhysicalDevice = g_vk_physical_device;
            init_info.Device = g_vk_device;
            init_info.QueueFamily = g_vk_queue_family;
            init_info.Queue = g_vk_queue;
            init_info.RenderPass = g_vk_render_pass;
            init_info.MinImageCount = std::max(2u, ctx.min_image_count);
            init_info.ImageCount = std::max(init_info.MinImageCount, ctx.image_count);
            init_info.MSAASamples = VK_SAMPLE_COUNT_1_BIT;
            init_info.DescriptorPoolSize = 8;

            if (ImGui_ImplVulkan_Init(&init_info)) {
                g_imgui_ctx_ready = true;
                init_ok = true;
            }
        }
    }

    if (!init_ok) {
        const VkSwapchainKHR failed = ctx.swapchain;
        CleanupBackendLocked();
        g_vk_failed_swapchain = failed;
        return false;
    }

    return true;
}

} // namespace

bool ShouldBlockGameInput() {
    if (g_menu_open_atomic.load(std::memory_order_acquire)) {
        return true;
    }

    const uint64_t grace_until = g_input_block_grace_until_ms.load(std::memory_order_acquire);
    return grace_until != 0u && GetTickCount64() < grace_until;
}

void OnBeforeResizeBuffers(IDXGISwapChain*) {
    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (g_backend == BackendKind::Dx11) {
        ReleaseDx11Backbuffer();
    } else if (g_backend == BackendKind::Dx12) {
        ReleaseDx12Backbuffers();
    }
}

void OnDx12CommandQueueDestroying(void* queue_ptr) {
    if (queue_ptr == nullptr) {
        return;
    }
    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (g_backend == BackendKind::Dx12 && g_dx12_active_queue == queue_ptr) {
        WaitForDx12Fence(g_dx12_fence_last_value);
        CleanupBackendLocked();
    }
}

void RenderFrame(
    IDXGISwapChain* swap_chain,
    ipc::GraphicsApi api,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed) {
    out_config_changed = false;
    if (swap_chain == nullptr || !state.IsOverlayEnabled()) {
        SetMenuOpenAtomic(false);
        return;
    }

    bool menu_open = false;
    if (!PollOverlayInputAndCheckVisibility(state, menu_open)) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);

    ScopedDx12QueueRef frame_dx12_queue;
    bool ready = false;
    if (api == ipc::GraphicsApi::DirectX11) {
        ready = EnsureDx11Ready(swap_chain);
    } else if (api == ipc::GraphicsApi::DirectX12) {
        ready = EnsureDx12Ready(swap_chain, frame_dx12_queue);
    }
    if (!ready) {
        return;
    }

    if (g_backend == BackendKind::Dx12 &&
        (g_dx12_device == nullptr || FAILED(g_dx12_device->GetDeviceRemovedReason()))) {
        CleanupBackendLocked();
        return;
    }

    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        if (!g_imgui_ctx_ready) {
            return;
        }

        if (g_backend == BackendKind::Dx11) {
            ImGui_ImplDX11_NewFrame();
        } else {
            dxgi_hook::ScopedInternalDx12ExecuteGuard exec_guard;
            ImGui_ImplDX12_NewFrame();
        }
        {
            xinput_hook::ScopedOverlayXInputAllow xinput_allow;
            ImGui_ImplWin32_NewFrame();
        }

        ImGuiIO& io = ImGui::GetIO();
        io.MouseDrawCursor = menu_open;

        ImGui::NewFrame();
        DrawOverlayUi(api, telemetry, active_flags, state, out_config_changed);
        ImGui::Render();

        SetMenuOpenAtomic(state.IsMenuOpen());
        g_want_capture_mouse.store(state.IsMenuOpen() && io.WantCaptureMouse, std::memory_order_relaxed);
        g_want_capture_keyboard.store(state.IsMenuOpen() && io.WantCaptureKeyboard, std::memory_order_relaxed);
    }

    if (g_backend == BackendKind::Dx11) {
        ID3D11RenderTargetView* prev_rtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
        ID3D11DepthStencilView* prev_dsv = nullptr;
        g_dx11_context->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, prev_rtvs, &prev_dsv);
        g_dx11_context->OMSetRenderTargets(1, &g_dx11_rtv, nullptr);
        ImGui_ImplDX11_RenderDrawData(ImGui::GetDrawData());
        g_dx11_context->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, prev_rtvs, prev_dsv);
        for (auto* rtv : prev_rtvs) {
            if (rtv != nullptr) rtv->Release();
        }
        if (prev_dsv != nullptr) prev_dsv->Release();
    } else if (g_backend == BackendKind::Dx12 && frame_dx12_queue.Get() != nullptr) {
        if (g_dx12_device == nullptr || FAILED(g_dx12_device->GetDeviceRemovedReason())) {
            CleanupBackendLocked();
            return;
        }
        ID3D12CommandQueue* active_queue = frame_dx12_queue.Get();
        IDXGISwapChain3* swap_chain3 = nullptr;
        if (FAILED(swap_chain->QueryInterface(__uuidof(IDXGISwapChain3), reinterpret_cast<void**>(&swap_chain3))) ||
            swap_chain3 == nullptr) {
            return;
        }
        const UINT backbuffer_idx = swap_chain3->GetCurrentBackBufferIndex();
        swap_chain3->Release();

        if (backbuffer_idx >= g_dx12_frames.size()) {
            return;
        }

        Dx12FrameContext& frame = g_dx12_frames[backbuffer_idx];
        if (frame.backbuffer == nullptr || frame.cmd_alloc == nullptr) {
            return;
        }

        WaitForDx12Fence(frame.fence_value);
        if (FAILED(frame.cmd_alloc->Reset())) {
            return;
        }
        if (FAILED(g_dx12_cmd_list->Reset(frame.cmd_alloc, nullptr))) {
            return;
        }

        D3D12_RESOURCE_BARRIER barrier{};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
        barrier.Transition.pResource = frame.backbuffer;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
        barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
        g_dx12_cmd_list->ResourceBarrier(1, &barrier);

        g_dx12_cmd_list->OMSetRenderTargets(1, &frame.rtv, FALSE, nullptr);
        g_dx12_cmd_list->SetDescriptorHeaps(1, &g_dx12_srv_heap);
        ImGui_ImplDX12_RenderDrawData(ImGui::GetDrawData(), g_dx12_cmd_list);

        barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
        barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
        g_dx12_cmd_list->ResourceBarrier(1, &barrier);

        if (SUCCEEDED(g_dx12_cmd_list->Close())) {
            ID3D12CommandList* cmd_lists[] = { g_dx12_cmd_list };
            {
                dxgi_hook::ScopedInternalDx12ExecuteGuard exec_guard;
                active_queue->ExecuteCommandLists(1, cmd_lists);
            }
            const UINT64 next_fence = g_dx12_fence_last_value + 1;
            if (SUCCEEDED(active_queue->Signal(g_dx12_fence, next_fence))) {
                g_dx12_fence_last_value = next_fence;
                frame.fence_value = next_fence;
            }
        }
    }
}

void OnOpenGLContextDeleting(HGLRC hglrc) {
    if (hglrc == nullptr) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (g_gl_failed_context == hglrc) {
        g_gl_failed_context = nullptr;
    }
    if (g_backend == BackendKind::OpenGL && g_gl_context == hglrc) {
        CleanupBackendLocked();
    }
}

void RenderOpenGLFrame(
    HDC hdc,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed) {
    out_config_changed = false;
    if (hdc == nullptr || !state.IsOverlayEnabled()) {
        SetMenuOpenAtomic(false);
        return;
    }

    const HWND hwnd = WindowFromDC(hdc);
    const HGLRC hglrc = DynamicWglGetCurrentContext();
    if (hwnd == nullptr || hglrc == nullptr) {
        return;
    }

    bool menu_open = false;
    if (!PollOverlayInputAndCheckVisibility(state, menu_open)) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (!EnsureOpenGLReady(hwnd, hglrc)) {
        return;
    }

    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        if (!g_imgui_ctx_ready) {
            return;
        }

        ImGui_ImplOpenGL3_NewFrame();
        {
            xinput_hook::ScopedOverlayXInputAllow xinput_allow;
            ImGui_ImplWin32_NewFrame();
        }

        ImGuiIO& io = ImGui::GetIO();
        io.MouseDrawCursor = menu_open;

        ImGui::NewFrame();
        DrawOverlayUi(ipc::GraphicsApi::OpenGL, telemetry, active_flags, state, out_config_changed);
        ImGui::Render();

        SetMenuOpenAtomic(state.IsMenuOpen());
        g_want_capture_mouse.store(state.IsMenuOpen() && io.WantCaptureMouse, std::memory_order_relaxed);
        g_want_capture_keyboard.store(state.IsMenuOpen() && io.WantCaptureKeyboard, std::memory_order_relaxed);
    }

    int prev_fbo = 0;
    bool restore_fbo = false;
    if (g_gl_get_integerv != nullptr && g_gl_bind_framebuffer != nullptr) {
        g_gl_get_integerv(kGlDrawFramebufferBinding, &prev_fbo);
        if (prev_fbo != 0) {
            g_gl_bind_framebuffer(kGlFramebuffer, 0u);
            restore_fbo = true;
        }
    }

    ImGui_ImplOpenGL3_RenderDrawData(ImGui::GetDrawData());

    if (restore_fbo) {
        g_gl_bind_framebuffer(kGlFramebuffer, static_cast<unsigned int>(prev_fbo));
    }
}

void OnVulkanSwapchainDestroying(VkDevice device, VkSwapchainKHR swapchain) {
    if (swapchain == VK_NULL_HANDLE) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (g_vk_failed_swapchain == swapchain) {
        g_vk_failed_swapchain = VK_NULL_HANDLE;
    }
    if (g_backend == BackendKind::Vulkan &&
        g_vk_swapchain == swapchain &&
        (device == VK_NULL_HANDLE || g_vk_device == device)) {
        CleanupBackendLocked();
    }
}

void OnVulkanDeviceDestroying(VkDevice device) {
    if (device == VK_NULL_HANDLE) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (g_backend == BackendKind::Vulkan && g_vk_device == device) {
        CleanupBackendLocked();
        g_vk_failed_swapchain = VK_NULL_HANDLE;
    }
}

VkSemaphore RenderVulkanFrame(
    const VulkanOverlayFrameContext& ctx,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed) {
    out_config_changed = false;
    if (!state.IsOverlayEnabled()) {
        SetMenuOpenAtomic(false);
        return VK_NULL_HANDLE;
    }

    bool menu_open = false;
    if (!PollOverlayInputAndCheckVisibility(state, menu_open)) {
        return VK_NULL_HANDLE;
    }

    std::lock_guard<std::mutex> lock(g_overlay_mutex);
    if (!EnsureVulkanReady(ctx) || ctx.image_index >= g_vk_frames.size()) {
        return VK_NULL_HANDLE;
    }

    {
        std::lock_guard<std::mutex> ctx_lock(g_imgui_ctx_mutex);
        if (!g_imgui_ctx_ready) {
            return VK_NULL_HANDLE;
        }

        ImGui_ImplVulkan_NewFrame();
        {
            xinput_hook::ScopedOverlayXInputAllow xinput_allow;
            ImGui_ImplWin32_NewFrame();
        }

        ImGuiIO& io = ImGui::GetIO();
        io.MouseDrawCursor = menu_open;

        ImGui::NewFrame();
        DrawOverlayUi(ipc::GraphicsApi::Vulkan, telemetry, active_flags, state, out_config_changed);
        ImGui::Render();

        SetMenuOpenAtomic(state.IsMenuOpen());
        g_want_capture_mouse.store(state.IsMenuOpen() && io.WantCaptureMouse, std::memory_order_relaxed);
        g_want_capture_keyboard.store(state.IsMenuOpen() && io.WantCaptureKeyboard, std::memory_order_relaxed);
    }

    VulkanFrameSlot& frame = g_vk_frames[ctx.image_index];
    if (frame.fence_submitted &&
        g_vk_dispatch.WaitForFences(g_vk_device, 1u, &frame.fence, VK_TRUE, 1000000000ULL) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }
    if (g_vk_dispatch.ResetCommandBuffer(frame.cmd_buf, 0u) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }

    VkCommandBufferBeginInfo begin_info{};
    begin_info.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
    begin_info.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (g_vk_dispatch.BeginCommandBuffer(frame.cmd_buf, &begin_info) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }

    VkRenderPassBeginInfo rp_begin{};
    rp_begin.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO;
    rp_begin.renderPass = g_vk_render_pass;
    rp_begin.framebuffer = frame.framebuffer;
    rp_begin.renderArea.offset = { 0, 0 };
    rp_begin.renderArea.extent = g_vk_extent;

    g_vk_dispatch.CmdBeginRenderPass(frame.cmd_buf, &rp_begin, VK_SUBPASS_CONTENTS_INLINE);
    ImGui_ImplVulkan_RenderDrawData(ImGui::GetDrawData(), frame.cmd_buf);
    g_vk_dispatch.CmdEndRenderPass(frame.cmd_buf);

    if (g_vk_dispatch.EndCommandBuffer(frame.cmd_buf) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }

    if (g_vk_dispatch.ResetFences(g_vk_device, 1u, &frame.fence) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }
    frame.fence_submitted = false;

    std::vector<VkPipelineStageFlags> wait_stages;
    VkSubmitInfo submit{};
    submit.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
    if (ctx.wait_semaphore_count > 0u && ctx.wait_semaphores != nullptr) {
        wait_stages.assign(ctx.wait_semaphore_count, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT);
        submit.waitSemaphoreCount = ctx.wait_semaphore_count;
        submit.pWaitSemaphores = ctx.wait_semaphores;
        submit.pWaitDstStageMask = wait_stages.data();
    }
    submit.commandBufferCount = 1u;
    submit.pCommandBuffers = &frame.cmd_buf;
    submit.signalSemaphoreCount = 1u;
    submit.pSignalSemaphores = &frame.semaphore;

    if (g_vk_dispatch.QueueSubmit(g_vk_queue, 1u, &submit, frame.fence) != VK_SUCCESS) {
        return VK_NULL_HANDLE;
    }
    frame.fence_submitted = true;

    return frame.semaphore;
}

void Shutdown() {
    {
        std::lock_guard<std::mutex> lock(g_overlay_mutex);
        CleanupBackendLocked(/*remove_wndproc=*/true);
        g_gl_failed_context = nullptr;
        g_vk_failed_swapchain = VK_NULL_HANDLE;
    }
    HMODULE xinput_to_free = nullptr;
    {
        std::lock_guard<std::mutex> xinput_lock(g_xinput_mutex);
        xinput_to_free = g_xinput_module;
        g_xinput_module = nullptr;
        g_xinput_get_state = nullptr;
        g_xinput_loaded = false;
    }
    if (xinput_to_free != nullptr) {
        FreeLibrary(xinput_to_free);
    }
}

} // namespace consolemode::overlay
