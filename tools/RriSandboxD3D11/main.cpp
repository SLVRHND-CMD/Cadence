#ifdef _WIN32

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <d3d11.h>
#include <d3d11sdklayers.h>
#include <dxgi1_2.h>
#include <dxgi1_5.h>
#include <windows.h>
#include <wrl/client.h>

#include "sandbox_common.h"

#include <cstdint>
#include <cstdio>
#include <fstream>
#include <string>
#include <utility>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {

constexpr UINT kInitialWidth = 1280;
constexpr UINT kInitialHeight = 720;

using ExportRriJsonFn = uint32_t(__cdecl*)(char*, uint32_t);

struct SandboxWindowState {
    bool resize_pending = false;
    UINT pending_width = kInitialWidth;
    UINT pending_height = kInitialHeight;
    bool export_requested = false;
};

struct SandboxResources {
    ComPtr<ID3D11Texture2D> scene_color;
    ComPtr<ID3D11RenderTargetView> scene_color_rtv;
    ComPtr<ID3D11ShaderResourceView> scene_color_srv;

    ComPtr<ID3D11Texture2D> depth_tex;
    ComPtr<ID3D11DepthStencilView> depth_dsv;
    ComPtr<ID3D11ShaderResourceView> depth_srv;

    ComPtr<ID3D11Texture2D> velocity_tex;
    ComPtr<ID3D11RenderTargetView> velocity_rtv;
    ComPtr<ID3D11ShaderResourceView> velocity_srv;

    ComPtr<ID3D11Texture2D> history_tex[2];
    ComPtr<ID3D11RenderTargetView> history_rtv[2];
    ComPtr<ID3D11ShaderResourceView> history_srv[2];
    ComPtr<ID3D11UnorderedAccessView> history_uav[2];

    ComPtr<ID3D11Texture2D> post_tex;
    ComPtr<ID3D11RenderTargetView> post_rtv;
    ComPtr<ID3D11ShaderResourceView> post_srv;
    ComPtr<ID3D11UnorderedAccessView> post_uav;

    ComPtr<ID3D11RenderTargetView> backbuffer_rtv;

    void Release() {
        backbuffer_rtv.Reset();
        post_uav.Reset();
        post_srv.Reset();
        post_rtv.Reset();
        post_tex.Reset();
        for (int i = 0; i < 2; ++i) {
            history_uav[i].Reset();
            history_srv[i].Reset();
            history_rtv[i].Reset();
            history_tex[i].Reset();
        }
        velocity_srv.Reset();
        velocity_rtv.Reset();
        velocity_tex.Reset();
        depth_srv.Reset();
        depth_dsv.Reset();
        depth_tex.Reset();
        scene_color_srv.Reset();
        scene_color_rtv.Reset();
        scene_color.Reset();
    }
};

bool ExportRriInventoryToFile(const std::string& output_path) {
    HMODULE hook_module = GetModuleHandleW(L"Cadence.Hook.x64.dll");
    if (hook_module == nullptr) {
        std::fprintf(stdout, "RRI export skipped: Cadence.Hook.x64.dll is not loaded.\n");
        return false;
    }

    auto export_fn = reinterpret_cast<ExportRriJsonFn>(
        GetProcAddress(hook_module, "cadence_hook_export_rri_inventory_json"));
    if (export_fn == nullptr) {
        std::fprintf(stderr, "RRI export failed: cadence_hook_export_rri_inventory_json export missing.\n");
        return false;
    }

    const uint32_t required_len = export_fn(nullptr, 0u);
    if (required_len == 0u) {
        std::fprintf(stdout, "RRI export returned empty inventory (inspector may be disabled).\n");
        return false;
    }

    std::vector<char> buffer(static_cast<size_t>(required_len) + 1u, '\0');
    const uint32_t written_len = export_fn(buffer.data(), static_cast<uint32_t>(buffer.size()));
    if (written_len == 0u) {
        std::fprintf(stderr, "RRI export failed while copying JSON payload.\n");
        return false;
    }

    std::ofstream out(output_path, std::ios::out | std::ios::binary | std::ios::trunc);
    if (!out.is_open()) {
        std::fprintf(stderr, "RRI export failed: could not open '%s' for writing.\n", output_path.c_str());
        return false;
    }

    const size_t bytes_to_write = (written_len < buffer.size()) ? static_cast<size_t>(written_len) : (buffer.size() - 1u);
    out.write(buffer.data(), static_cast<std::streamsize>(bytes_to_write));
    out.close();
    if (!out) {
        std::fprintf(stderr, "RRI export failed: write error for '%s'.\n", output_path.c_str());
        return false;
    }

    std::fprintf(stdout, "RRI inventory exported (%zu bytes) -> %s\n", bytes_to_write, output_path.c_str());
    return true;
}

bool CreateSandboxResources(
    ID3D11Device* device,
    IDXGISwapChain1* swapchain,
    UINT width,
    UINT height,
    SandboxResources& res) {
    res.Release();

    ComPtr<ID3D11Texture2D> backbuffer;
    if (FAILED(swapchain->GetBuffer(0, IID_PPV_ARGS(&backbuffer)))) {
        return false;
    }
    if (FAILED(device->CreateRenderTargetView(backbuffer.Get(), nullptr, &res.backbuffer_rtv))) {
        return false;
    }

    D3D11_TEXTURE2D_DESC hdr_desc{};
    hdr_desc.Width = width;
    hdr_desc.Height = height;
    hdr_desc.MipLevels = 1;
    hdr_desc.ArraySize = 1;
    hdr_desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
    hdr_desc.SampleDesc.Count = 1;
    hdr_desc.Usage = D3D11_USAGE_DEFAULT;
    hdr_desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

    if (FAILED(device->CreateTexture2D(&hdr_desc, nullptr, &res.scene_color)) ||
        FAILED(device->CreateRenderTargetView(res.scene_color.Get(), nullptr, &res.scene_color_rtv)) ||
        FAILED(device->CreateShaderResourceView(res.scene_color.Get(), nullptr, &res.scene_color_srv))) {
        return false;
    }

    D3D11_TEXTURE2D_DESC depth_desc = hdr_desc;
    depth_desc.Format = DXGI_FORMAT_R32_TYPELESS;
    depth_desc.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;

    D3D11_DEPTH_STENCIL_VIEW_DESC dsv_desc{};
    dsv_desc.Format = DXGI_FORMAT_D32_FLOAT;
    dsv_desc.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;

    D3D11_SHADER_RESOURCE_VIEW_DESC dsrv_desc{};
    dsrv_desc.Format = DXGI_FORMAT_R32_FLOAT;
    dsrv_desc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    dsrv_desc.Texture2D.MipLevels = 1;

    if (FAILED(device->CreateTexture2D(&depth_desc, nullptr, &res.depth_tex)) ||
        FAILED(device->CreateDepthStencilView(res.depth_tex.Get(), &dsv_desc, &res.depth_dsv)) ||
        FAILED(device->CreateShaderResourceView(res.depth_tex.Get(), &dsrv_desc, &res.depth_srv))) {
        return false;
    }

    D3D11_TEXTURE2D_DESC vel_desc = hdr_desc;
    vel_desc.Width = width > 1 ? width / 2 : 1;
    vel_desc.Height = height > 1 ? height / 2 : 1;
    vel_desc.Format = DXGI_FORMAT_R16G16_FLOAT;
    if (FAILED(device->CreateTexture2D(&vel_desc, nullptr, &res.velocity_tex)) ||
        FAILED(device->CreateRenderTargetView(res.velocity_tex.Get(), nullptr, &res.velocity_rtv)) ||
        FAILED(device->CreateShaderResourceView(res.velocity_tex.Get(), nullptr, &res.velocity_srv))) {
        return false;
    }

    D3D11_TEXTURE2D_DESC uav_desc = hdr_desc;
    uav_desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS;

    for (int i = 0; i < 2; ++i) {
        if (FAILED(device->CreateTexture2D(&uav_desc, nullptr, &res.history_tex[i])) ||
            FAILED(device->CreateRenderTargetView(res.history_tex[i].Get(), nullptr, &res.history_rtv[i])) ||
            FAILED(device->CreateShaderResourceView(res.history_tex[i].Get(), nullptr, &res.history_srv[i])) ||
            FAILED(device->CreateUnorderedAccessView(res.history_tex[i].Get(), nullptr, &res.history_uav[i]))) {
            return false;
        }
    }

    if (FAILED(device->CreateTexture2D(&uav_desc, nullptr, &res.post_tex)) ||
        FAILED(device->CreateRenderTargetView(res.post_tex.Get(), nullptr, &res.post_rtv)) ||
        FAILED(device->CreateShaderResourceView(res.post_tex.Get(), nullptr, &res.post_srv)) ||
        FAILED(device->CreateUnorderedAccessView(res.post_tex.Get(), nullptr, &res.post_uav))) {
        return false;
    }

    return true;
}

void RecordSandboxFrame(
    ID3D11DeviceContext* immediate,
    ID3D11DeviceContext* deferred,
    SandboxResources& res,
    uint64_t frame_index) {
    const float clear_scene[4] = {0.06f, 0.10f, 0.16f, 1.0f};
    const float clear_vel[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    const float clear_post[4] = {0.02f, 0.04f, 0.08f, 1.0f};

    // Pass 1: HDR scene color + depth
    ID3D11RenderTargetView* scene_rtv = res.scene_color_rtv.Get();
    immediate->OMSetRenderTargets(1, &scene_rtv, res.depth_dsv.Get());
    immediate->ClearRenderTargetView(scene_rtv, clear_scene);
    immediate->ClearDepthStencilView(res.depth_dsv.Get(), D3D11_CLEAR_DEPTH, 1.0f, 0);

    // Pass 2: Deferred context half-res velocity-like pass
    ID3D11RenderTargetView* vel_rtv = res.velocity_rtv.Get();
    deferred->OMSetRenderTargets(1, &vel_rtv, nullptr);
    deferred->ClearRenderTargetView(vel_rtv, clear_vel);
    ComPtr<ID3D11CommandList> cmd_list;
    if (SUCCEEDED(deferred->FinishCommandList(FALSE, &cmd_list)) && cmd_list) {
        immediate->ExecuteCommandList(cmd_list.Get(), FALSE);
    }

    // Pass 3: Temporal history ping-pong (read prev SRV, write curr UAV/RTV)
    const int prev_idx = static_cast<int>((frame_index + 1u) & 1u);
    const int curr_idx = static_cast<int>(frame_index & 1u);
    ID3D11ShaderResourceView* srvs[3] = {
        res.scene_color_srv.Get(),
        res.velocity_srv.Get(),
        res.history_srv[prev_idx].Get(),
    };
    immediate->OMSetRenderTargets(0, nullptr, nullptr);
    immediate->CSSetShaderResources(0, 3, srvs);
    ID3D11UnorderedAccessView* hist_uav = res.history_uav[curr_idx].Get();
    immediate->CSSetUnorderedAccessViews(0, 1, &hist_uav, nullptr);

    // Pass 4: Post-process intermediate
    ID3D11ShaderResourceView* hist_read = res.history_srv[curr_idx].Get();
    ID3D11UnorderedAccessView* null_uav = nullptr;
    immediate->CSSetUnorderedAccessViews(0, 1, &null_uav, nullptr);
    immediate->CSSetShaderResources(0, 1, &hist_read);
    ID3D11RenderTargetView* post_rtv = res.post_rtv.Get();
    immediate->OMSetRenderTargets(1, &post_rtv, nullptr);
    immediate->ClearRenderTargetView(post_rtv, clear_post);

    // Pass 5: Swapchain backbuffer output
    ID3D11RenderTargetView* bb_rtv = res.backbuffer_rtv.Get();
    immediate->OMSetRenderTargets(1, &bb_rtv, nullptr);
    immediate->ClearRenderTargetView(bb_rtv, clear_post);
    ID3D11ShaderResourceView* null_srvs[3] = {nullptr, nullptr, nullptr};
    immediate->CSSetShaderResources(0, 3, null_srvs);
}

LRESULT CALLBACK SandboxWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    auto* state = reinterpret_cast<SandboxWindowState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    switch (msg) {
        case WM_NCCREATE: {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
            return DefWindowProcW(hwnd, msg, wp, lp);
        }
        case WM_SIZE:
            if (state != nullptr && wp != SIZE_MINIMIZED) {
                const UINT new_w = static_cast<UINT>(LOWORD(lp));
                const UINT new_h = static_cast<UINT>(HIWORD(lp));
                if (new_w > 0u && new_h > 0u) {
                    state->pending_width = new_w;
                    state->pending_height = new_h;
                    state->resize_pending = true;
                }
            }
            return 0;
        case WM_KEYDOWN:
            if (state != nullptr && wp == VK_F9) {
                state->export_requested = true;
                return 0;
            }
            break;
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
        default:
            break;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace

int main(int argc, char** argv) {
    const cadence::sandbox::SandboxCommonOptions opts = cadence::sandbox::ParseCommonOptions(argc, argv);
    const std::string export_path = opts.export_rri_path.empty() ? "rri-inventory.json" : opts.export_rri_path;
    const UINT sync_interval = opts.sync_interval_specified ? static_cast<UINT>(opts.sync_interval) : 1u;

    cadence::sandbox::HookLoadResult hook_result{};
    cadence::sandbox::FrameStatsSummary stats{};
    bool did_resize = false;
    int exit_code = 0;
    const char* note = "";

    const auto write_metrics = [&]() {
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "DirectX11",
            stats,
            did_resize,
            hook_result,
            exit_code,
            note);
    };

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = SandboxWndProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"CadenceRriSandboxD3D11";
    RegisterClassExW(&wc);

    SandboxWindowState win_state;
    HWND hwnd = CreateWindowExW(
        0,
        wc.lpszClassName,
        L"Cadence RRI Sandbox (D3D11)",
        WS_OVERLAPPEDWINDOW,
        CW_USEDEFAULT,
        CW_USEDEFAULT,
        static_cast<int>(kInitialWidth),
        static_cast<int>(kInitialHeight),
        nullptr,
        nullptr,
        wc.hInstance,
        &win_state);
    if (!hwnd) {
        exit_code = 1;
        note = "CreateWindowExW failed";
        write_metrics();
        return exit_code;
    }

    if (!opts.load_hook_path.empty()) {
        hook_result = cadence::sandbox::LoadCadenceHookAndWait(opts.load_hook_path);
    }

    D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> immediate;
    UINT create_flags = opts.enable_debug ? D3D11_CREATE_DEVICE_DEBUG : 0u;
    HRESULT create_hr = D3D11CreateDevice(
        nullptr,
        D3D_DRIVER_TYPE_HARDWARE,
        nullptr,
        create_flags,
        &level,
        1,
        D3D11_SDK_VERSION,
        &device,
        nullptr,
        &immediate);
    if (FAILED(create_hr) && opts.enable_debug) {
        std::fprintf(stderr, "Warning: D3D11 debug layer unavailable (hr=0x%08lX); retrying without D3D11_CREATE_DEVICE_DEBUG.\n",
            static_cast<unsigned long>(create_hr));
        create_hr = D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            0u,
            &level,
            1,
            D3D11_SDK_VERSION,
            &device,
            nullptr,
            &immediate);
    }
    if (FAILED(create_hr)) {
        DestroyWindow(hwnd);
        exit_code = 2;
        note = "D3D11CreateDevice failed";
        write_metrics();
        return exit_code;
    }

    ComPtr<ID3D11DeviceContext> deferred;
    if (FAILED(device->CreateDeferredContext(0, &deferred))) {
        DestroyWindow(hwnd);
        exit_code = 3;
        note = "CreateDeferredContext failed";
        write_metrics();
        return exit_code;
    }

    ComPtr<IDXGIDevice> dxgi_device;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    if (FAILED(device.As(&dxgi_device)) ||
        FAILED(dxgi_device->GetAdapter(&adapter)) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
        DestroyWindow(hwnd);
        exit_code = 4;
        note = "Failed to acquire IDXGIFactory2";
        write_metrics();
        return exit_code;
    }

    bool tearing_supported = false;
    if (sync_interval == 0u) {
        ComPtr<IDXGIFactory5> factory5;
        if (SUCCEEDED(factory.As(&factory5))) {
            BOOL allow_tearing = FALSE;
            if (SUCCEEDED(factory5->CheckFeatureSupport(
                    DXGI_FEATURE_PRESENT_ALLOW_TEARING,
                    &allow_tearing,
                    sizeof(allow_tearing)))) {
                tearing_supported = (allow_tearing == TRUE);
            }
        }
    }
    const UINT swapchain_flags = (sync_interval == 0u && tearing_supported)
        ? static_cast<UINT>(DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)
        : 0u;
    const UINT present_flags = (sync_interval == 0u && tearing_supported)
        ? static_cast<UINT>(DXGI_PRESENT_ALLOW_TEARING)
        : 0u;

    DXGI_SWAP_CHAIN_DESC1 sc_desc{};
    sc_desc.Width = kInitialWidth;
    sc_desc.Height = kInitialHeight;
    sc_desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sc_desc.SampleDesc.Count = 1;
    sc_desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sc_desc.BufferCount = 2;
    sc_desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    sc_desc.Flags = swapchain_flags;

    ComPtr<IDXGISwapChain1> swapchain;
    if (FAILED(factory->CreateSwapChainForHwnd(device.Get(), hwnd, &sc_desc, nullptr, nullptr, &swapchain))) {
        DestroyWindow(hwnd);
        exit_code = 5;
        note = "CreateSwapChainForHwnd failed";
        write_metrics();
        return exit_code;
    }

    SandboxResources res;
    if (!CreateSandboxResources(device.Get(), swapchain.Get(), kInitialWidth, kInitialHeight, res)) {
        DestroyWindow(hwnd);
        exit_code = 6;
        note = "CreateSandboxResources failed";
        write_metrics();
        return exit_code;
    }

    win_state.resize_pending = false;
    ShowWindow(hwnd, SW_SHOW);

    LARGE_INTEGER qpc_freq{};
    QueryPerformanceFrequency(&qpc_freq);
    LARGE_INTEGER prev_tick{};
    QueryPerformanceCounter(&prev_tick);

    std::vector<double> frame_times_ms;
    if (opts.max_frames > 0u) {
        frame_times_ms.reserve(static_cast<size_t>(opts.max_frames));
    }

    uint64_t frame = 0;
    bool running = true;
    bool resize_triggered = false;
    while (running) {
        if (opts.resize_at_frame > 0u && frame == opts.resize_at_frame && !resize_triggered) {
            resize_triggered = true;
            cadence::sandbox::TriggerWindowResize(hwnd, 960, 540);
        }

        MSG msg{};
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
            if (msg.message == WM_QUIT) {
                running = false;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (!running) {
            break;
        }

        if (win_state.resize_pending) {
            const UINT new_w = win_state.pending_width;
            const UINT new_h = win_state.pending_height;
            win_state.resize_pending = false;
            immediate->OMSetRenderTargets(0, nullptr, nullptr);
            immediate->ClearState();
            res.Release();
            if (SUCCEEDED(swapchain->ResizeBuffers(0, new_w, new_h, DXGI_FORMAT_UNKNOWN, swapchain_flags))) {
                if (CreateSandboxResources(device.Get(), swapchain.Get(), new_w, new_h, res)) {
                    did_resize = true;
                } else {
                    exit_code = 7;
                    note = "CreateSandboxResources failed after ResizeBuffers";
                    break;
                }
            }
        }

        if (win_state.export_requested) {
            win_state.export_requested = false;
            ExportRriInventoryToFile(export_path);
        }

        RecordSandboxFrame(immediate.Get(), deferred.Get(), res, frame);
        swapchain->Present(sync_interval, present_flags);

        LARGE_INTEGER now_tick{};
        QueryPerformanceCounter(&now_tick);
        if (qpc_freq.QuadPart > 0) {
            const double dt_ms = static_cast<double>(now_tick.QuadPart - prev_tick.QuadPart) * 1000.0 /
                                 static_cast<double>(qpc_freq.QuadPart);
            if (frame > 0u) {
                frame_times_ms.push_back(dt_ms);
            }
        }
        prev_tick = now_tick;
        ++frame;

        if (opts.max_frames > 0u && frame >= opts.max_frames) {
            break;
        }
    }

    if (exit_code == 0 && !opts.export_rri_path.empty()) {
        if (!ExportRriInventoryToFile(export_path)) {
            note = "RRI export skipped or empty";
        }
    }

    stats = cadence::sandbox::ComputeFrameStats(std::move(frame_times_ms), frame);
    std::fprintf(stdout, "frames=%llu median_frame_ms=%.3f p99_frame_ms=%.3f\n",
        static_cast<unsigned long long>(stats.frames),
        stats.median_ms,
        stats.p99_ms);

    res.Release();
    swapchain.Reset();
    deferred.Reset();
    immediate.Reset();
    if (opts.enable_debug) {
        ComPtr<ID3D11Debug> d3d_debug;
        if (SUCCEEDED(device.As(&d3d_debug))) {
            d3d_debug->ReportLiveDeviceObjects(D3D11_RLDO_DETAIL | D3D11_RLDO_IGNORE_INTERNAL);
        }
    }
    device.Reset();
    DestroyWindow(hwnd);
    write_metrics();
    return exit_code;
}

#else

int main() {
    return 0;
}

#endif
