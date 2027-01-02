#ifdef _WIN32

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include "sandbox_common.h"

#include <windows.h>
#include <d3d12.h>
#include <d3d12sdklayers.h>
#include <dxgi1_4.h>
#include <dxgi1_5.h>
#include <wrl/client.h>

#include <cmath>
#include <cstdint>
#include <cstdio>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

constexpr UINT kInitialWidth = 1280u;
constexpr UINT kInitialHeight = 720u;
constexpr UINT kResizeWidth = 960u;
constexpr UINT kResizeHeight = 540u;
constexpr UINT kBufferCount = 2u;
constexpr DWORD kFenceWaitTimeoutMs = 15000u;
constexpr wchar_t kWindowClassName[] = L"CadenceSandboxD3D12Class";
constexpr wchar_t kWindowTitle[] = L"Cadence Validation Sandbox (D3D12)";

struct SandboxWindowState {
    bool resize_pending = false;
    UINT pending_width = kInitialWidth;
    UINT pending_height = kInitialHeight;
};

struct SandboxResources {
    ComPtr<IDXGIFactory4> factory;
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> command_queue;
    ComPtr<IDXGISwapChain3> swapchain;
    ComPtr<ID3D12DescriptorHeap> rtv_heap;
    ComPtr<ID3D12Resource> render_targets[kBufferCount];
    ComPtr<ID3D12CommandAllocator> command_allocators[kBufferCount];
    ComPtr<ID3D12GraphicsCommandList> command_list;
    ComPtr<ID3D12Fence> fence;
    HANDLE fence_event = nullptr;
    UINT rtv_descriptor_size = 0u;
    uint64_t next_fence_value = 1u;
    HWND hwnd = nullptr;
    HINSTANCE hinstance = nullptr;
    bool class_registered = false;
};

void FormatHrNote(char* buffer, size_t buffer_size, const char* step, HRESULT hr) {
    if (buffer == nullptr || buffer_size == 0u) {
        return;
    }
    std::snprintf(
        buffer,
        buffer_size,
        "%s failed (hr=0x%08lX)",
        step != nullptr ? step : "D3D12 operation",
        static_cast<unsigned long>(hr));
}

LRESULT CALLBACK SandboxWndProc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    if (msg == WM_NCCREATE) {
        const auto* create_struct = reinterpret_cast<const CREATESTRUCTW*>(lparam);
        if (create_struct != nullptr) {
            SetWindowLongPtrW(
                hwnd,
                GWLP_USERDATA,
                reinterpret_cast<LONG_PTR>(create_struct->lpCreateParams));
        }
        return DefWindowProcW(hwnd, msg, wparam, lparam);
    }

    auto* state = reinterpret_cast<SandboxWindowState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));

    switch (msg) {
        case WM_SIZE:
            if (state != nullptr && wparam != SIZE_MINIMIZED) {
                const UINT width = static_cast<UINT>(LOWORD(lparam));
                const UINT height = static_cast<UINT>(HIWORD(lparam));
                if (width > 0u && height > 0u) {
                    state->pending_width = width;
                    state->pending_height = height;
                    state->resize_pending = true;
                }
            }
            return 0;

        case WM_KEYDOWN:
            if (wparam == VK_ESCAPE) {
                PostQuitMessage(0);
                return 0;
            }
            break;

        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;

        default:
            break;
    }

    return DefWindowProcW(hwnd, msg, wparam, lparam);
}

bool WaitForGpu(SandboxResources& res, char* note, size_t note_size, HRESULT* out_hr) {
    if (res.command_queue == nullptr || res.fence == nullptr || res.fence_event == nullptr) {
        return true;
    }

    const uint64_t signal_value = res.next_fence_value++;
    const HRESULT signal_hr = res.command_queue->Signal(res.fence.Get(), signal_value);
    if (FAILED(signal_hr)) {
        if (out_hr != nullptr) {
            *out_hr = signal_hr;
        }
        FormatHrNote(note, note_size, "ID3D12CommandQueue::Signal", signal_hr);
        return false;
    }

    const uint64_t completed = res.fence->GetCompletedValue();
    if (completed == UINT64_MAX) {
        const HRESULT reason = res.device != nullptr ? res.device->GetDeviceRemovedReason() : DXGI_ERROR_DEVICE_REMOVED;
        if (out_hr != nullptr) {
            *out_hr = reason;
        }
        FormatHrNote(note, note_size, "ID3D12Fence::GetCompletedValue device removed", reason);
        return false;
    }

    if (completed < signal_value) {
        const HRESULT event_hr = res.fence->SetEventOnCompletion(signal_value, res.fence_event);
        if (FAILED(event_hr)) {
            if (out_hr != nullptr) {
                *out_hr = event_hr;
            }
            FormatHrNote(note, note_size, "ID3D12Fence::SetEventOnCompletion", event_hr);
            return false;
        }

        const DWORD wait_result = WaitForSingleObject(res.fence_event, kFenceWaitTimeoutMs);
        if (wait_result != WAIT_OBJECT_0) {
            if (out_hr != nullptr) {
                *out_hr = E_FAIL;
            }
            if (note != nullptr && note_size > 0u) {
                std::snprintf(
                    note,
                    note_size,
                    "WaitForSingleObject(fence) failed (result=%lu)",
                    static_cast<unsigned long>(wait_result));
            }
            return false;
        }
    }

    return true;
}

void ReleaseBackbuffers(SandboxResources& res) {
    for (UINT i = 0u; i < kBufferCount; ++i) {
        res.render_targets[i].Reset();
    }
}

bool CreateBackbufferRtvs(SandboxResources& res, char* note, size_t note_size) {
    D3D12_CPU_DESCRIPTOR_HANDLE rtv_handle = res.rtv_heap->GetCPUDescriptorHandleForHeapStart();
    for (UINT i = 0u; i < kBufferCount; ++i) {
        const HRESULT hr = res.swapchain->GetBuffer(i, IID_PPV_ARGS(&res.render_targets[i]));
        if (FAILED(hr) || res.render_targets[i] == nullptr) {
            FormatHrNote(note, note_size, "IDXGISwapChain3::GetBuffer", hr);
            return false;
        }
        res.device->CreateRenderTargetView(res.render_targets[i].Get(), nullptr, rtv_handle);
        rtv_handle.ptr += static_cast<SIZE_T>(res.rtv_descriptor_size);
    }
    return true;
}

void CleanupResources(SandboxResources& res) {
    char ignore_note[128] = {};
    (void)WaitForGpu(res, ignore_note, sizeof(ignore_note), nullptr);

    if (res.fence_event != nullptr) {
        CloseHandle(res.fence_event);
        res.fence_event = nullptr;
    }

    res.fence.Reset();
    res.command_list.Reset();
    for (UINT i = 0u; i < kBufferCount; ++i) {
        res.command_allocators[i].Reset();
    }
    ReleaseBackbuffers(res);
    res.rtv_heap.Reset();
    res.swapchain.Reset();
    res.command_queue.Reset();
    res.device.Reset();
    res.factory.Reset();

    if (res.hwnd != nullptr) {
        DestroyWindow(res.hwnd);
        res.hwnd = nullptr;
    }
    if (res.class_registered && res.hinstance != nullptr) {
        UnregisterClassW(kWindowClassName, res.hinstance);
        res.class_registered = false;
    }
}

bool CreateD3D12DeviceWithFallback(IDXGIFactory4* factory, ComPtr<ID3D12Device>& out_device, char* note, size_t note_size) {
    ComPtr<IDXGIAdapter1> adapter;
    for (UINT adapter_index = 0u;
         factory->EnumAdapters1(adapter_index, adapter.ReleaseAndGetAddressOf()) == S_OK;
         ++adapter_index) {
        if (adapter == nullptr) {
            continue;
        }
        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(adapter->GetDesc1(&desc))) {
            continue;
        }
        if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0u) {
            continue;
        }

        const HRESULT hr = D3D12CreateDevice(
            adapter.Get(),
            D3D_FEATURE_LEVEL_11_0,
            IID_PPV_ARGS(out_device.ReleaseAndGetAddressOf()));
        if (SUCCEEDED(hr) && out_device != nullptr) {
            std::fprintf(stdout, "Using D3D12 hardware adapter: %ls\n", desc.Description);
            return true;
        }
    }

    std::fprintf(stdout, "No suitable D3D12 hardware adapter found; falling back to WARP.\n");
    ComPtr<IDXGIAdapter1> warp_adapter;
    const HRESULT warp_enum_hr = factory->EnumWarpAdapter(IID_PPV_ARGS(&warp_adapter));
    if (FAILED(warp_enum_hr) || warp_adapter == nullptr) {
        FormatHrNote(note, note_size, "IDXGIFactory4::EnumWarpAdapter", warp_enum_hr);
        return false;
    }

    DXGI_ADAPTER_DESC1 warp_desc{};
    if (SUCCEEDED(warp_adapter->GetDesc1(&warp_desc))) {
        std::fprintf(stdout, "Using D3D12 WARP adapter: %ls\n", warp_desc.Description);
    }

    const HRESULT warp_hr = D3D12CreateDevice(
        warp_adapter.Get(),
        D3D_FEATURE_LEVEL_11_0,
        IID_PPV_ARGS(out_device.ReleaseAndGetAddressOf()));
    if (FAILED(warp_hr) || out_device == nullptr) {
        FormatHrNote(note, note_size, "D3D12CreateDevice(WARP)", warp_hr);
        return false;
    }
    return true;
}

} // namespace

int main(int argc, char** argv) {
    const cadence::sandbox::SandboxCommonOptions opts =
        cadence::sandbox::ParseCommonOptions(argc, argv);
    const UINT sync_interval = opts.sync_interval_specified ? opts.sync_interval : 0u;

    cadence::sandbox::HookLoadResult hook_result;
    if (!opts.load_hook_path.empty()) {
        // Load Cadence hook before creating DXGI factory, D3D12 device, queue, or swapchain.
        hook_result = cadence::sandbox::LoadCadenceHookAndWait(opts.load_hook_path);
    }

    SandboxResources res;
    SandboxWindowState win_state;
    std::vector<double> frame_times_ms;
    uint64_t frame = 0u;
    bool did_resize = false;
    bool resize_triggered = false;
    bool tearing_supported = false;
    UINT swapchain_flags = 0u;
    int exit_code = 1;
    char note[256] = {};

    do {
        if (opts.enable_debug) {
            ComPtr<ID3D12Debug> debug_controller;
            const HRESULT debug_hr = D3D12GetDebugInterface(IID_PPV_ARGS(&debug_controller));
            if (SUCCEEDED(debug_hr) && debug_controller != nullptr) {
                debug_controller->EnableDebugLayer();
                std::fprintf(stdout, "D3D12 debug layer enabled.\n");
            } else {
                std::fprintf(
                    stderr,
                    "Warning: D3D12 debug layer unavailable (hr=0x%08lX); continuing.\n",
                    static_cast<unsigned long>(debug_hr));
            }
        }

        const HRESULT factory_hr = CreateDXGIFactory1(IID_PPV_ARGS(&res.factory));
        if (FAILED(factory_hr) || res.factory == nullptr) {
            FormatHrNote(note, sizeof(note), "CreateDXGIFactory1", factory_hr);
            break;
        }

        ComPtr<IDXGIFactory5> factory5;
        if (SUCCEEDED(res.factory.As(&factory5)) && factory5 != nullptr) {
            BOOL allow_tearing = FALSE;
            if (SUCCEEDED(factory5->CheckFeatureSupport(
                    DXGI_FEATURE_PRESENT_ALLOW_TEARING,
                    &allow_tearing,
                    static_cast<UINT>(sizeof(allow_tearing))))) {
                tearing_supported = (allow_tearing == TRUE);
            }
        }
        swapchain_flags = tearing_supported
            ? static_cast<UINT>(DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)
            : 0u;

        if (!CreateD3D12DeviceWithFallback(res.factory.Get(), res.device, note, sizeof(note))) {
            break;
        }

        D3D12_COMMAND_QUEUE_DESC queue_desc{};
        queue_desc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        queue_desc.Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
        queue_desc.Flags = D3D12_COMMAND_QUEUE_FLAG_NONE;
        queue_desc.NodeMask = 0u;

        const HRESULT queue_hr = res.device->CreateCommandQueue(
            &queue_desc,
            IID_PPV_ARGS(&res.command_queue));
        if (FAILED(queue_hr) || res.command_queue == nullptr) {
            FormatHrNote(note, sizeof(note), "ID3D12Device::CreateCommandQueue", queue_hr);
            break;
        }

        res.hinstance = GetModuleHandleW(nullptr);
        WNDCLASSEXW wc{};
        wc.cbSize = static_cast<UINT>(sizeof(wc));
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = SandboxWndProc;
        wc.hInstance = res.hinstance;
        wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)); // IDC_ARROW
        wc.lpszClassName = kWindowClassName;

        if (RegisterClassExW(&wc) == 0) {
            std::snprintf(
                note,
                sizeof(note),
                "RegisterClassExW failed (err=%lu)",
                static_cast<unsigned long>(GetLastError()));
            break;
        }
        res.class_registered = true;

        RECT window_rect{ 0, 0, static_cast<LONG>(kInitialWidth), static_cast<LONG>(kInitialHeight) };
        AdjustWindowRect(&window_rect, WS_OVERLAPPEDWINDOW, FALSE);

        res.hwnd = CreateWindowExW(
            0u,
            kWindowClassName,
            kWindowTitle,
            WS_OVERLAPPEDWINDOW,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            window_rect.right - window_rect.left,
            window_rect.bottom - window_rect.top,
            nullptr,
            nullptr,
            res.hinstance,
            &win_state);
        if (res.hwnd == nullptr) {
            std::snprintf(
                note,
                sizeof(note),
                "CreateWindowExW failed (err=%lu)",
                static_cast<unsigned long>(GetLastError()));
            break;
        }

        ShowWindow(res.hwnd, SW_SHOW);
        UpdateWindow(res.hwnd);

        DXGI_SWAP_CHAIN_DESC1 swapchain_desc{};
        swapchain_desc.Width = kInitialWidth;
        swapchain_desc.Height = kInitialHeight;
        swapchain_desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        swapchain_desc.Stereo = FALSE;
        swapchain_desc.SampleDesc.Count = 1u;
        swapchain_desc.SampleDesc.Quality = 0u;
        swapchain_desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        swapchain_desc.BufferCount = kBufferCount;
        swapchain_desc.Scaling = DXGI_SCALING_STRETCH;
        swapchain_desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        swapchain_desc.AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED;
        swapchain_desc.Flags = swapchain_flags;

        ComPtr<IDXGISwapChain1> swapchain1;
        const HRESULT swapchain_hr = res.factory->CreateSwapChainForHwnd(
            res.command_queue.Get(),
            res.hwnd,
            &swapchain_desc,
            nullptr,
            nullptr,
            &swapchain1);
        if (FAILED(swapchain_hr) || swapchain1 == nullptr) {
            FormatHrNote(note, sizeof(note), "IDXGIFactory4::CreateSwapChainForHwnd", swapchain_hr);
            break;
        }

        (void)res.factory->MakeWindowAssociation(res.hwnd, DXGI_MWA_NO_ALT_ENTER);

        const HRESULT sc3_hr = swapchain1.As(&res.swapchain);
        if (FAILED(sc3_hr) || res.swapchain == nullptr) {
            FormatHrNote(note, sizeof(note), "IDXGISwapChain1::As(IDXGISwapChain3)", sc3_hr);
            break;
        }

        // Ignore any WM_SIZE fired synchronously during initial window creation.
        win_state.resize_pending = false;

        D3D12_DESCRIPTOR_HEAP_DESC rtv_heap_desc{};
        rtv_heap_desc.NumDescriptors = kBufferCount;
        rtv_heap_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        rtv_heap_desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE;
        rtv_heap_desc.NodeMask = 0u;

        const HRESULT heap_hr = res.device->CreateDescriptorHeap(
            &rtv_heap_desc,
            IID_PPV_ARGS(&res.rtv_heap));
        if (FAILED(heap_hr) || res.rtv_heap == nullptr) {
            FormatHrNote(note, sizeof(note), "ID3D12Device::CreateDescriptorHeap(RTV)", heap_hr);
            break;
        }

        res.rtv_descriptor_size = res.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
        if (!CreateBackbufferRtvs(res, note, sizeof(note))) {
            break;
        }

        bool allocators_ok = true;
        for (UINT i = 0u; i < kBufferCount; ++i) {
            const HRESULT alloc_hr = res.device->CreateCommandAllocator(
                D3D12_COMMAND_LIST_TYPE_DIRECT,
                IID_PPV_ARGS(&res.command_allocators[i]));
            if (FAILED(alloc_hr) || res.command_allocators[i] == nullptr) {
                FormatHrNote(note, sizeof(note), "ID3D12Device::CreateCommandAllocator", alloc_hr);
                allocators_ok = false;
                break;
            }
        }
        if (!allocators_ok) {
            break;
        }

        UINT frame_index = res.swapchain->GetCurrentBackBufferIndex();
        const HRESULT list_hr = res.device->CreateCommandList(
            0u,
            D3D12_COMMAND_LIST_TYPE_DIRECT,
            res.command_allocators[frame_index].Get(),
            nullptr,
            IID_PPV_ARGS(&res.command_list));
        if (FAILED(list_hr) || res.command_list == nullptr) {
            FormatHrNote(note, sizeof(note), "ID3D12Device::CreateCommandList", list_hr);
            break;
        }

        const HRESULT close_init_hr = res.command_list->Close();
        if (FAILED(close_init_hr)) {
            FormatHrNote(note, sizeof(note), "ID3D12GraphicsCommandList::Close(init)", close_init_hr);
            break;
        }

        const HRESULT fence_hr = res.device->CreateFence(0u, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&res.fence));
        if (FAILED(fence_hr) || res.fence == nullptr) {
            FormatHrNote(note, sizeof(note), "ID3D12Device::CreateFence", fence_hr);
            break;
        }

        res.fence_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (res.fence_event == nullptr) {
            std::snprintf(
                note,
                sizeof(note),
                "CreateEventW failed (err=%lu)",
                static_cast<unsigned long>(GetLastError()));
            break;
        }

        LARGE_INTEGER qpc_freq{};
        QueryPerformanceFrequency(&qpc_freq);
        LARGE_INTEGER prev_counter{};
        QueryPerformanceCounter(&prev_counter);

        const UINT present_flags = (sync_interval == 0u && tearing_supported)
            ? static_cast<UINT>(DXGI_PRESENT_ALLOW_TEARING)
            : 0u;

        bool running = true;
        bool loop_failed = false;

        while (running) {
            MSG msg{};
            while (PeekMessageW(&msg, nullptr, 0u, 0u, PM_REMOVE)) {
                if (msg.message == WM_QUIT) {
                    running = false;
                    break;
                }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            if (!running) {
                break;
            }

            if (opts.resize_at_frame > 0u && frame == opts.resize_at_frame && !resize_triggered) {
                resize_triggered = true;
                cadence::sandbox::TriggerWindowResize(
                    res.hwnd,
                    static_cast<int>(kResizeWidth),
                    static_cast<int>(kResizeHeight));
            }

            if (win_state.resize_pending) {
                win_state.resize_pending = false;
                if (win_state.pending_width > 0u && win_state.pending_height > 0u) {
                    if (!WaitForGpu(res, note, sizeof(note), nullptr)) {
                        loop_failed = true;
                        break;
                    }
                    ReleaseBackbuffers(res);

                    const HRESULT resize_hr = res.swapchain->ResizeBuffers(
                        kBufferCount,
                        win_state.pending_width,
                        win_state.pending_height,
                        DXGI_FORMAT_R8G8B8A8_UNORM,
                        swapchain_flags);
                    if (FAILED(resize_hr)) {
                        FormatHrNote(note, sizeof(note), "IDXGISwapChain3::ResizeBuffers", resize_hr);
                        loop_failed = true;
                        break;
                    }

                    if (!CreateBackbufferRtvs(res, note, sizeof(note))) {
                        loop_failed = true;
                        break;
                    }

                    frame_index = res.swapchain->GetCurrentBackBufferIndex();
                    did_resize = true;
                }
            }

            const HRESULT reset_alloc_hr = res.command_allocators[frame_index]->Reset();
            if (FAILED(reset_alloc_hr)) {
                FormatHrNote(note, sizeof(note), "ID3D12CommandAllocator::Reset", reset_alloc_hr);
                loop_failed = true;
                break;
            }

            const HRESULT reset_list_hr = res.command_list->Reset(
                res.command_allocators[frame_index].Get(),
                nullptr);
            if (FAILED(reset_list_hr)) {
                FormatHrNote(note, sizeof(note), "ID3D12GraphicsCommandList::Reset", reset_list_hr);
                loop_failed = true;
                break;
            }

            D3D12_RESOURCE_BARRIER to_rt{};
            to_rt.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            to_rt.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
            to_rt.Transition.pResource = res.render_targets[frame_index].Get();
            to_rt.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
            to_rt.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
            to_rt.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
            res.command_list->ResourceBarrier(1u, &to_rt);

            D3D12_CPU_DESCRIPTOR_HANDLE rtv_handle = res.rtv_heap->GetCPUDescriptorHandleForHeapStart();
            rtv_handle.ptr += static_cast<SIZE_T>(frame_index) * static_cast<SIZE_T>(res.rtv_descriptor_size);

            const double t = static_cast<double>(frame) * 0.04;
            const float clear_color[4] = {
                static_cast<float>(0.5 + 0.45 * std::sin(t)),
                static_cast<float>(0.5 + 0.45 * std::sin(t + 2.09439510239)),
                static_cast<float>(0.5 + 0.45 * std::sin(t + 4.18879020479)),
                1.0f
            };
            res.command_list->ClearRenderTargetView(rtv_handle, clear_color, 0u, nullptr);

            D3D12_RESOURCE_BARRIER to_present{};
            to_present.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
            to_present.Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE;
            to_present.Transition.pResource = res.render_targets[frame_index].Get();
            to_present.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
            to_present.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
            to_present.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
            res.command_list->ResourceBarrier(1u, &to_present);

            const HRESULT close_hr = res.command_list->Close();
            if (FAILED(close_hr)) {
                FormatHrNote(note, sizeof(note), "ID3D12GraphicsCommandList::Close", close_hr);
                loop_failed = true;
                break;
            }

            // Execute on the direct queue so Cadence's dx12_queue_registry tracks it.
            ID3D12CommandList* command_lists[] = { res.command_list.Get() };
            res.command_queue->ExecuteCommandLists(1u, command_lists);

            const HRESULT present_hr = res.swapchain->Present(sync_interval, present_flags);
            if (FAILED(present_hr)) {
                FormatHrNote(note, sizeof(note), "IDXGISwapChain3::Present", present_hr);
                loop_failed = true;
                break;
            }

            if (!WaitForGpu(res, note, sizeof(note), nullptr)) {
                loop_failed = true;
                break;
            }

            frame_index = res.swapchain->GetCurrentBackBufferIndex();

            LARGE_INTEGER frame_end{};
            QueryPerformanceCounter(&frame_end);
            if (frame > 0u && qpc_freq.QuadPart > 0) {
                const double dt_ms =
                    static_cast<double>(frame_end.QuadPart - prev_counter.QuadPart) * 1000.0 /
                    static_cast<double>(qpc_freq.QuadPart);
                frame_times_ms.push_back(dt_ms);
            }
            prev_counter = frame_end;

            ++frame;
            if (opts.max_frames > 0u && frame >= opts.max_frames) {
                break;
            }
        }

        if (!loop_failed) {
            exit_code = 0;
        }
    } while (false);

    if (exit_code != 0 && note[0] != '\0') {
        std::fprintf(stderr, "SandboxD3D12 error: %s\n", note);
    }

    const cadence::sandbox::FrameStatsSummary stats =
        cadence::sandbox::ComputeFrameStats(frame_times_ms, frame);
    std::fprintf(
        stdout,
        "frames=%llu median_frame_ms=%.3f p99_frame_ms=%.3f\n",
        static_cast<unsigned long long>(stats.frames),
        stats.median_ms,
        stats.p99_ms);

    cadence::sandbox::WriteMetricsJson(
        opts.metrics_json_path,
        "DirectX12",
        stats,
        did_resize,
        hook_result,
        exit_code,
        note);

    CleanupResources(res);
    return exit_code;
}

#else

int main() {
    return 0;
}

#endif // _WIN32
