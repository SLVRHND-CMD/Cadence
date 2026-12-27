#ifdef _WIN32

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <d3d11.h>
#include <dxgi1_2.h>
#include <windows.h>
#include <wrl/client.h>

#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <string>

using Microsoft::WRL::ComPtr;

namespace {

constexpr UINT kInitialWidth = 1280;
constexpr UINT kInitialHeight = 720;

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
    if (msg == WM_DESTROY) {
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

uint64_t ParseMaxFrames(int argc, char** argv) {
    for (int i = 1; i + 1 < argc; ++i) {
        if (std::strcmp(argv[i], "--frames") == 0) {
            const long long val = std::atoll(argv[i + 1]);
            return val > 0 ? static_cast<uint64_t>(val) : 0u;
        }
    }
    return 0u;
}

} // namespace

int main(int argc, char** argv) {
    const uint64_t max_frames = ParseMaxFrames(argc, argv);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = SandboxWndProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"CadenceRriSandboxD3D11";
    RegisterClassExW(&wc);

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
        nullptr);
    if (!hwnd) {
        return 1;
    }

    D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> immediate;
    if (FAILED(D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            0,
            &level,
            1,
            D3D11_SDK_VERSION,
            &device,
            nullptr,
            &immediate))) {
        DestroyWindow(hwnd);
        return 2;
    }

    ComPtr<ID3D11DeviceContext> deferred;
    if (FAILED(device->CreateDeferredContext(0, &deferred))) {
        DestroyWindow(hwnd);
        return 3;
    }

    ComPtr<IDXGIDevice> dxgi_device;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    if (FAILED(device.As(&dxgi_device)) ||
        FAILED(dxgi_device->GetAdapter(&adapter)) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(&factory)))) {
        DestroyWindow(hwnd);
        return 4;
    }

    DXGI_SWAP_CHAIN_DESC1 sc_desc{};
    sc_desc.Width = kInitialWidth;
    sc_desc.Height = kInitialHeight;
    sc_desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sc_desc.SampleDesc.Count = 1;
    sc_desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sc_desc.BufferCount = 2;
    sc_desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;

    ComPtr<IDXGISwapChain1> swapchain;
    if (FAILED(factory->CreateSwapChainForHwnd(device.Get(), hwnd, &sc_desc, nullptr, nullptr, &swapchain))) {
        DestroyWindow(hwnd);
        return 5;
    }

    SandboxResources res;
    if (!CreateSandboxResources(device.Get(), swapchain.Get(), kInitialWidth, kInitialHeight, res)) {
        DestroyWindow(hwnd);
        return 6;
    }

    ShowWindow(hwnd, SW_SHOW);

    uint64_t frame = 0;
    bool running = true;
    while (running) {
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

        RecordSandboxFrame(immediate.Get(), deferred.Get(), res, frame);
        swapchain->Present(1, 0);
        ++frame;

        if (max_frames > 0u && frame >= max_frames) {
            break;
        }
    }

    res.Release();
    DestroyWindow(hwnd);
    return 0;
}

#else

int main() {
    return 0;
}

#endif
