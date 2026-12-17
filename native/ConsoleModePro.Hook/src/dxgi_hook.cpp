#include "dxgi_hook.h"
#include "hook_runtime.h"
#include "overlay_renderer.h"
#include "consolemode/dx12_queue_registry.h"
#include "consolemode/swapchain_policy.h"

#include <windows.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_5.h>

#include <algorithm>
#include <atomic>
#include <mutex>
#include <unordered_map>

namespace consolemode::dxgi_hook {

namespace {

using PresentFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using ResizeBuffersFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using Present1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
using CreateSwapChainFn = HRESULT(STDMETHODCALLTYPE*)(IDXGIFactory*, IUnknown*, DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**);
using CreateSwapChainForHwndFn = HRESULT(STDMETHODCALLTYPE*)(
    IDXGIFactory2*,
    IUnknown*,
    HWND,
    const DXGI_SWAP_CHAIN_DESC1*,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC*,
    IDXGIOutput*,
    IDXGISwapChain1**);
using ExecuteCommandListsFn = void(STDMETHODCALLTYPE*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);

struct SwapChainTrackInfo {
    uint32_t injected_flags = 0;
    bool has_allow_tearing = false;
    bool flip_upgraded = false;
    bool owns_waitable_object = false;
    HANDLE waitable_handle = nullptr;
};

PresentFn g_orig_present = nullptr;
ResizeBuffersFn g_orig_resize_buffers = nullptr;
Present1Fn g_orig_present1 = nullptr;
CreateSwapChainFn g_orig_create_swapchain = nullptr;
CreateSwapChainForHwndFn g_orig_create_swapchain_for_hwnd = nullptr;
ExecuteCommandListsFn g_orig_execute_command_lists = nullptr;

std::mutex g_track_mutex;
std::unordered_map<IDXGISwapChain*, SwapChainTrackInfo> g_tracked_swapchains;
std::atomic<size_t> g_tracked_swapchain_count{0};

std::atomic<bool> g_initialized{false};
std::atomic<bool> g_in_internal_create{false};
std::atomic<uint32_t> g_detected_api{static_cast<uint32_t>(ipc::GraphicsApi::Unknown)};
std::atomic<uint64_t> g_dx12_registry_gen{1};
thread_local bool t_in_internal_dx12_execute = false;
thread_local ID3D12CommandQueue* t_last_observed_dx12_queue = nullptr;
thread_local uint64_t t_last_observed_dx12_gen = 0;
thread_local uint32_t t_dx12_exec_sample_counter = 0;

// {6F24C6B1-8E65-43B8-9C07-4D87A4062011}
constexpr GUID kSwapChainDestructionNotifierGuid =
    { 0x6f24c6b1, 0x8e65, 0x43b8, { 0x9c, 0x07, 0x4d, 0x87, 0xa4, 0x06, 0x20, 0x11 } };
// {91D8A41F-6B2C-4E19-B342-2E8A55C07B93}
constexpr GUID kDx12QueueDestructionNotifierGuid =
    { 0x91d8a41f, 0x6b2c, 0x4e19, { 0xb3, 0x42, 0x2e, 0x8a, 0x55, 0xc0, 0x7b, 0x93 } };

class ComDestructionNotifier final : public IUnknown {
public:
    using CallbackFn = void(*)(uintptr_t);

    ComDestructionNotifier(uintptr_t target, CallbackFn callback)
        : target_(target), callback_(callback) {}

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override {
        if (ppvObject == nullptr) {
            return E_POINTER;
        }
        if (riid == __uuidof(IUnknown)) {
            *ppvObject = static_cast<IUnknown*>(this);
            AddRef();
            return S_OK;
        }
        *ppvObject = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return ref_count_.fetch_add(1, std::memory_order_relaxed) + 1;
    }

    ULONG STDMETHODCALLTYPE Release() override {
        const ULONG remaining = ref_count_.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (remaining == 0) {
            if (callback_ != nullptr && target_ != 0) {
                callback_(target_);
            }
            delete this;
        }
        return remaining;
    }

private:
    std::atomic<ULONG> ref_count_{1};
    uintptr_t target_ = 0;
    CallbackFn callback_ = nullptr;
};

void OnTrackedSwapChainDestroyed(uintptr_t swap_chain_ptr) {
    auto* swap_chain = reinterpret_cast<IDXGISwapChain*>(swap_chain_ptr);
    GlobalDx12QueueRegistry().UnregisterSwapChain(swap_chain_ptr);

    HANDLE waitable_to_close = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(swap_chain);
        if (it != g_tracked_swapchains.end()) {
            waitable_to_close = it->second.waitable_handle;
            g_tracked_swapchains.erase(it);
            g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
        }
    }

    if (waitable_to_close != nullptr) {
        CloseHandle(waitable_to_close);
    }
}

void OnDx12CommandQueueDestroyed(uintptr_t queue_ptr) {
    GlobalDx12QueueRegistry().UnregisterCommandQueue(queue_ptr);
    g_dx12_registry_gen.fetch_add(1, std::memory_order_release);
}

void AttachSwapChainDestructionNotifier(IDXGISwapChain* swap_chain) {
    if (swap_chain == nullptr) {
        return;
    }
    auto* notifier = new ComDestructionNotifier(
        reinterpret_cast<uintptr_t>(swap_chain),
        &OnTrackedSwapChainDestroyed);
    swap_chain->SetPrivateDataInterface(kSwapChainDestructionNotifierGuid, notifier);
    notifier->Release();
}

void AttachDx12QueueDestructionNotifier(ID3D12CommandQueue* queue) {
    if (queue == nullptr) {
        return;
    }
    IUnknown* existing = nullptr;
    UINT data_size = sizeof(existing);
    if (SUCCEEDED(queue->GetPrivateData(kDx12QueueDestructionNotifierGuid, &data_size, &existing)) &&
        existing != nullptr) {
        existing->Release();
        return;
    }

    auto* notifier = new ComDestructionNotifier(
        reinterpret_cast<uintptr_t>(queue),
        &OnDx12CommandQueueDestroyed);
    queue->SetPrivateDataInterface(kDx12QueueDestructionNotifierGuid, notifier);
    notifier->Release();
}

bool IsFlipCompatibleFormat(DXGI_FORMAT fmt, bool& out_is_srgb) {
    out_is_srgb = false;
    switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
            out_is_srgb = true;
            return false;

        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_B8G8R8A8_UNORM:
        case DXGI_FORMAT_R10G10B10A2_UNORM:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
            return true;

        default:
            return false;
    }
}

bool IsDirectX11Device(IUnknown* device) {
    if (device == nullptr) {
        return false;
    }

    ID3D11Device* d3d11_device = nullptr;
    if (SUCCEEDED(device->QueryInterface(__uuidof(ID3D11Device), reinterpret_cast<void**>(&d3d11_device))) &&
        d3d11_device != nullptr) {
        d3d11_device->Release();
        return true;
    }

    return false;
}

void TryRegisterD3D12SwapChainQueue(IDXGISwapChain* swap_chain, IUnknown* maybe_queue) {
    if (swap_chain == nullptr || maybe_queue == nullptr) {
        return;
    }

    ID3D12CommandQueue* queue = nullptr;
    if (SUCCEEDED(maybe_queue->QueryInterface(__uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&queue))) &&
        queue != nullptr) {
        if (queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT) {
            ID3D12Device* dev = nullptr;
            if (SUCCEEDED(queue->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) && dev != nullptr) {
                AttachSwapChainDestructionNotifier(swap_chain);
                AttachDx12QueueDestructionNotifier(queue);
                GlobalDx12QueueRegistry().RegisterAuthoritativeSwapChainQueue(
                    reinterpret_cast<uintptr_t>(swap_chain),
                    reinterpret_cast<uintptr_t>(dev),
                    reinterpret_cast<uintptr_t>(queue));
                dev->Release();
            }
        }
        queue->Release();
    }
}

bool QueryTearingSupport(IUnknown* factory_unk) {
    if (factory_unk == nullptr) {
        return false;
    }

    IDXGIFactory5* factory5 = nullptr;
    if (FAILED(factory_unk->QueryInterface(__uuidof(IDXGIFactory5), reinterpret_cast<void**>(&factory5))) ||
        factory5 == nullptr) {
        return false;
    }

    BOOL allow_tearing = FALSE;
    HRESULT hr = factory5->CheckFeatureSupport(
        DXGI_FEATURE_PRESENT_ALLOW_TEARING,
        &allow_tearing,
        sizeof(allow_tearing));
    factory5->Release();

    return SUCCEEDED(hr) && allow_tearing != FALSE;
}

void TrackSwapChain(IDXGISwapChain* swap_chain, const policy::SwapChainUpgradeDecision& decision, uint32_t final_flags) {
    if (swap_chain == nullptr) {
        return;
    }

    SwapChainTrackInfo info{};
    info.injected_flags = decision.injected_flags_mask;
    info.has_allow_tearing = (final_flags & policy::kDxgiFlagAllowTearing) != 0u;
    info.flip_upgraded = decision.use_flip_discard;
    info.owns_waitable_object = (decision.injected_flags_mask & policy::kDxgiFlagFrameLatencyWaitableObject) != 0u;

    if (info.owns_waitable_object) {
        IDXGISwapChain2* swap_chain2 = nullptr;
        if (SUCCEEDED(swap_chain->QueryInterface(__uuidof(IDXGISwapChain2), reinterpret_cast<void**>(&swap_chain2))) &&
            swap_chain2 != nullptr) {
            swap_chain2->SetMaximumFrameLatency(1);
            info.waitable_handle = swap_chain2->GetFrameLatencyWaitableObject();
            swap_chain2->Release();
        }
        if (info.waitable_handle == nullptr) {
            info.owns_waitable_object = false;
        }
    }

    uint32_t active_mask = 0;
    if (info.flip_upgraded) {
        active_mask |= ipc::FlagForceFlipModel;
    }
    if (info.has_allow_tearing) {
        active_mask |= ipc::FlagAllowTearing;
    }
    if (active_mask != 0u) {
        hook_runtime::AddActiveFlags(active_mask);
    }

    AttachSwapChainDestructionNotifier(swap_chain);

    std::lock_guard<std::mutex> lock(g_track_mutex);
    auto it = g_tracked_swapchains.find(swap_chain);
    if (it != g_tracked_swapchains.end() && it->second.waitable_handle != nullptr) {
        CloseHandle(it->second.waitable_handle);
    }
    g_tracked_swapchains[swap_chain] = info;
    g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
}

ipc::GraphicsApi DetectSwapChainApi(IDXGISwapChain* swap_chain) {
    if (swap_chain == nullptr) {
        return ipc::GraphicsApi::Unknown;
    }

    ID3D12Device* d3d12_device = nullptr;
    if (SUCCEEDED(swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&d3d12_device))) &&
        d3d12_device != nullptr) {
        d3d12_device->Release();
        return ipc::GraphicsApi::DirectX12;
    }

    ID3D11Device* d3d11_device = nullptr;
    if (SUCCEEDED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&d3d11_device))) &&
        d3d11_device != nullptr) {
        d3d11_device->Release();
        return ipc::GraphicsApi::DirectX11;
    }

    return ipc::GraphicsApi::Unknown;
}

struct DxgiOverlayContext {
    IDXGISwapChain* swap_chain = nullptr;
    ipc::GraphicsApi api = ipc::GraphicsApi::Unknown;
};

void DxgiOverlayCallback(
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed,
    void* user_data) {
    const auto* ctx = static_cast<const DxgiOverlayContext*>(user_data);
    if (ctx == nullptr) {
        out_config_changed = false;
        return;
    }
    overlay::RenderFrame(
        ctx->swap_chain,
        ctx->api,
        telemetry,
        active_flags,
        state,
        out_config_changed);
}

UINT ComputePresentFlagsForSync(IDXGISwapChain* self, UINT sync_interval, UINT raw_flags, bool has_allow_tearing) {
    UINT out_flags = raw_flags;
    if (sync_interval != 0u) {
        out_flags &= ~policy::kDxgiPresentAllowTearing;
        return out_flags;
    }

    if (has_allow_tearing &&
        self != nullptr &&
        hook_runtime::WantAllowTearing() &&
        (out_flags & (policy::kDxgiPresentTest | policy::kDxgiPresentAllowTearing)) == 0u) {
        BOOL is_fullscreen = FALSE;
        self->GetFullscreenState(&is_fullscreen, nullptr);
        if (policy::ShouldInjectPresentTearing(
                sync_interval,
                out_flags,
                has_allow_tearing,
                is_fullscreen != FALSE,
                true)) {
            out_flags |= DXGI_PRESENT_ALLOW_TEARING;
        }
    }

    return out_flags;
}

template <typename PresentCallerFn>
HRESULT ExecuteDxgiPresentPipeline(
    IDXGISwapChain* self,
    UINT sync_interval,
    UINT flags,
    int depth_before,
    PresentCallerFn&& call_original_present) {
    const bool is_present_test = (flags & policy::kDxgiPresentTest) != 0u;
    if (is_present_test || depth_before > 0) {
        return call_original_present(sync_interval, flags);
    }

    HANDLE owned_waitable = nullptr;
    bool has_allow_tearing = false;
    bool flip_upgraded = false;
    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end()) {
            if (it->second.owns_waitable_object) {
                owned_waitable = it->second.waitable_handle;
            }
            has_allow_tearing = it->second.has_allow_tearing;
            flip_upgraded = it->second.flip_upgraded;
        }
    }

    if (owned_waitable != nullptr &&
        hook_runtime::CurrentPacingMode() == ipc::PacingMode::WaitableSwapChain) {
        WaitForSingleObjectEx(owned_waitable, 50, FALSE);
    }

    ipc::GraphicsApi api = static_cast<ipc::GraphicsApi>(g_detected_api.load(std::memory_order_relaxed));
    if (api == ipc::GraphicsApi::Unknown) {
        api = DetectSwapChainApi(self);
        if (api != ipc::GraphicsApi::Unknown) {
            g_detected_api.store(static_cast<uint32_t>(api), std::memory_order_relaxed);
        }
    }

    DxgiOverlayContext cb_ctx{ self, api };
    hook_runtime::ProcessPresentBoundary(api, depth_before, &DxgiOverlayCallback, &cb_ctx);

    const UINT final_flags = ComputePresentFlagsForSync(self, sync_interval, flags, has_allow_tearing);

    // DXGI_SWAP_EFFECT_FLIP_DISCARD unbinds the backbuffer RTV on Present().
    // Save and re-bind OM render targets for legacy Blt-model DX11 games we upgraded to Flip Model.
    if (flip_upgraded && api == ipc::GraphicsApi::DirectX11 && self != nullptr) {
        ID3D11Device* d3d11_dev = nullptr;
        if (SUCCEEDED(self->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&d3d11_dev))) &&
            d3d11_dev != nullptr) {
            ID3D11DeviceContext* ctx = nullptr;
            d3d11_dev->GetImmediateContext(&ctx);
            if (ctx != nullptr) {
                ID3D11RenderTargetView* saved_rtvs[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
                ID3D11DepthStencilView* saved_dsv = nullptr;
                ctx->OMGetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, saved_rtvs, &saved_dsv);

                const HRESULT hr = call_original_present(sync_interval, final_flags);

                ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, saved_rtvs, saved_dsv);
                for (auto* rtv : saved_rtvs) {
                    if (rtv != nullptr) {
                        rtv->Release();
                    }
                }
                if (saved_dsv != nullptr) {
                    saved_dsv->Release();
                }
                ctx->Release();
                d3d11_dev->Release();
                return hr;
            }
            d3d11_dev->Release();
        }
    }

    return call_original_present(sync_interval, final_flags);
}

thread_local bool t_in_create_swapchain = false;

struct ScopedCreateGuard {
    bool active = false;
    ScopedCreateGuard() {
        if (!t_in_create_swapchain) {
            t_in_create_swapchain = true;
            active = true;
        }
    }
    ~ScopedCreateGuard() {
        if (active) {
            t_in_create_swapchain = false;
        }
    }
};

void STDMETHODCALLTYPE HookedExecuteCommandLists(
    ID3D12CommandQueue* self,
    UINT num_command_lists,
    ID3D12CommandList* const* command_lists) {
    if (!g_in_internal_create.load(std::memory_order_relaxed) &&
        !t_in_internal_dx12_execute &&
        self != nullptr) {
        const uint64_t gen = g_dx12_registry_gen.load(std::memory_order_acquire);
        const bool should_sample =
            (t_last_observed_dx12_queue != self) ||
            (t_last_observed_dx12_gen != gen) ||
            ((++t_dx12_exec_sample_counter & 63u) == 0u);
        if (should_sample) {
            if (self->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT) {
                ID3D12Device* dev = nullptr;
                if (SUCCEEDED(self->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) && dev != nullptr) {
                    if (t_last_observed_dx12_queue != self || t_last_observed_dx12_gen != gen) {
                        AttachDx12QueueDestructionNotifier(self);
                    }
                    GlobalDx12QueueRegistry().ObserveExecuteCommandLists(
                        reinterpret_cast<uintptr_t>(dev),
                        reinterpret_cast<uintptr_t>(self),
                        GetCurrentThreadId());
                    dev->Release();
                    t_last_observed_dx12_queue = self;
                    t_last_observed_dx12_gen = gen;
                }
            }
        }
    }

    g_orig_execute_command_lists(self, num_command_lists, command_lists);
}

HRESULT STDMETHODCALLTYPE HookedPresent(IDXGISwapChain* self, UINT sync_interval, UINT flags) {
    hook_runtime::ScopedPresentScope scope;
    return ExecuteDxgiPresentPipeline(
        self,
        sync_interval,
        flags,
        scope.DepthBefore(),
        [self](UINT si, UINT fl) -> HRESULT {
            return g_orig_present(self, si, fl);
        });
}

HRESULT STDMETHODCALLTYPE HookedPresent1(
    IDXGISwapChain1* self,
    UINT sync_interval,
    UINT present_flags,
    const DXGI_PRESENT_PARAMETERS* present_parameters) {
    hook_runtime::ScopedPresentScope scope;
    return ExecuteDxgiPresentPipeline(
        self,
        sync_interval,
        present_flags,
        scope.DepthBefore(),
        [self, present_parameters](UINT si, UINT fl) -> HRESULT {
            return g_orig_present1(self, si, fl, present_parameters);
        });
}

HRESULT STDMETHODCALLTYPE HookedResizeBuffers(
    IDXGISwapChain* self,
    UINT buffer_count,
    UINT width,
    UINT height,
    DXGI_FORMAT new_format,
    UINT swap_chain_flags) {
    hook_runtime::ResetPacer();

    overlay::OnBeforeResizeBuffers(self);

    uint32_t injected_flags = 0;
    bool flip_upgraded = false;
    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end()) {
            injected_flags = it->second.injected_flags;
            flip_upgraded = it->second.flip_upgraded;
        }
    }

    UINT effective_buffer_count = buffer_count;
    if (flip_upgraded && effective_buffer_count == 1u) {
        effective_buffer_count = 2u;
    }

    const UINT merged_flags = policy::ComputeResizeBuffersFlags(swap_chain_flags, injected_flags);
    return g_orig_resize_buffers(self, effective_buffer_count, width, height, new_format, merged_flags);
}

HRESULT STDMETHODCALLTYPE HookedCreateSwapChain(
    IDXGIFactory* self,
    IUnknown* pDevice,
    DXGI_SWAP_CHAIN_DESC* pDesc,
    IDXGISwapChain** ppSwapChain) {
    if (g_in_internal_create.load(std::memory_order_relaxed)) {
        return g_orig_create_swapchain(self, pDevice, pDesc, ppSwapChain);
    }

    auto call_and_register = [&](DXGI_SWAP_CHAIN_DESC* desc) -> HRESULT {
        const HRESULT hr = g_orig_create_swapchain(self, pDevice, desc, ppSwapChain);
        if (SUCCEEDED(hr) && ppSwapChain != nullptr && *ppSwapChain != nullptr) {
            TryRegisterD3D12SwapChainQueue(*ppSwapChain, pDevice);
        }
        return hr;
    };

    if (t_in_create_swapchain || pDevice == nullptr || pDesc == nullptr || ppSwapChain == nullptr) {
        return call_and_register(pDesc);
    }

    ScopedCreateGuard guard;

    const HookConfigSnapshot cfg = hook_runtime::ReadConfigSnapshot();
    if (!cfg.applies_to_this_process || !IsDirectX11Device(pDevice)) {
        return call_and_register(pDesc);
    }

    bool is_srgb = false;
    const bool flip_compatible = IsFlipCompatibleFormat(pDesc->BufferDesc.Format, is_srgb);
    const bool current_is_flip = pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL ||
                                 pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_DISCARD;

    policy::SwapChainUpgradeRequest req{};
    req.is_dx11 = true;
    req.windowed = pDesc->Windowed != FALSE;
    req.sample_count = pDesc->SampleDesc.Count;
    req.buffer_count = pDesc->BufferCount;
    req.is_srgb_format = is_srgb;
    req.is_flip_compatible_format = flip_compatible;
    req.current_swap_effect_is_flip = current_is_flip;
    req.current_flags = pDesc->Flags;
    req.tearing_supported = QueryTearingSupport(self);
    req.want_flip_model = (cfg.flags & ipc::FlagForceFlipModel) != 0u;
    req.want_allow_tearing = (cfg.flags & ipc::FlagAllowTearing) != 0u;
    req.want_waitable_object = (cfg.pacing_mode == ipc::PacingMode::WaitableSwapChain);

    const policy::SwapChainUpgradeDecision decision = policy::EvaluateSwapChainUpgrade(req);
    if (!decision.should_upgrade) {
        return call_and_register(pDesc);
    }

    DXGI_SWAP_CHAIN_DESC upgraded_desc = *pDesc;
    if (decision.use_flip_discard) {
        upgraded_desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    }
    upgraded_desc.BufferCount = decision.target_buffer_count;
    upgraded_desc.Flags |= decision.injected_flags_mask;

    HRESULT hr = call_and_register(&upgraded_desc);
    if (SUCCEEDED(hr) && *ppSwapChain != nullptr) {
        TrackSwapChain(*ppSwapChain, decision, upgraded_desc.Flags);
        return hr;
    }

    // Retry unmodified descriptor so game startup never breaks if DXGI rejects the upgrade.
    return call_and_register(pDesc);
}

HRESULT STDMETHODCALLTYPE HookedCreateSwapChainForHwnd(
    IDXGIFactory2* self,
    IUnknown* pDevice,
    HWND hWnd,
    const DXGI_SWAP_CHAIN_DESC1* pDesc,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* pFullscreenDesc,
    IDXGIOutput* pRestrictToOutput,
    IDXGISwapChain1** ppSwapChain) {
    if (g_in_internal_create.load(std::memory_order_relaxed)) {
        return g_orig_create_swapchain_for_hwnd(self, pDevice, hWnd, pDesc, pFullscreenDesc, pRestrictToOutput, ppSwapChain);
    }

    auto call_and_register = [&](const DXGI_SWAP_CHAIN_DESC1* desc) -> HRESULT {
        const HRESULT hr = g_orig_create_swapchain_for_hwnd(
            self, pDevice, hWnd, desc, pFullscreenDesc, pRestrictToOutput, ppSwapChain);
        if (SUCCEEDED(hr) && ppSwapChain != nullptr && *ppSwapChain != nullptr) {
            TryRegisterD3D12SwapChainQueue(*ppSwapChain, pDevice);
        }
        return hr;
    };

    if (t_in_create_swapchain || pDevice == nullptr || pDesc == nullptr || ppSwapChain == nullptr) {
        return call_and_register(pDesc);
    }

    ScopedCreateGuard guard;

    const HookConfigSnapshot cfg = hook_runtime::ReadConfigSnapshot();
    if (!cfg.applies_to_this_process || !IsDirectX11Device(pDevice)) {
        return call_and_register(pDesc);
    }

    bool is_srgb = false;
    const bool flip_compatible = IsFlipCompatibleFormat(pDesc->Format, is_srgb);
    const bool current_is_flip = pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL ||
                                 pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_DISCARD;
    const bool windowed = (pFullscreenDesc == nullptr) || (pFullscreenDesc->Windowed != FALSE);

    policy::SwapChainUpgradeRequest req{};
    req.is_dx11 = true;
    req.windowed = windowed;
    req.sample_count = pDesc->SampleDesc.Count;
    req.buffer_count = pDesc->BufferCount;
    req.is_srgb_format = is_srgb;
    req.is_flip_compatible_format = flip_compatible;
    req.current_swap_effect_is_flip = current_is_flip;
    req.current_flags = pDesc->Flags;
    req.tearing_supported = QueryTearingSupport(self);
    req.want_flip_model = (cfg.flags & ipc::FlagForceFlipModel) != 0u;
    req.want_allow_tearing = (cfg.flags & ipc::FlagAllowTearing) != 0u;
    req.want_waitable_object = (cfg.pacing_mode == ipc::PacingMode::WaitableSwapChain);

    const policy::SwapChainUpgradeDecision decision = policy::EvaluateSwapChainUpgrade(req);
    if (!decision.should_upgrade) {
        return call_and_register(pDesc);
    }

    DXGI_SWAP_CHAIN_DESC1 upgraded_desc = *pDesc;
    if (decision.use_flip_discard) {
        upgraded_desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    }
    upgraded_desc.BufferCount = decision.target_buffer_count;
    upgraded_desc.Flags |= decision.injected_flags_mask;

    HRESULT hr = call_and_register(&upgraded_desc);
    if (SUCCEEDED(hr) && *ppSwapChain != nullptr) {
        TrackSwapChain(*ppSwapChain, decision, upgraded_desc.Flags);
        return hr;
    }

    // Retry unmodified descriptor on fallback.
    return call_and_register(pDesc);
}

struct DxgiVtableAddresses {
    void* present = nullptr;
    void* resize_buffers = nullptr;
    void* present1 = nullptr;
    void* create_swapchain = nullptr;
    void* create_swapchain_for_hwnd = nullptr;
    void* d3d12_execute_command_lists = nullptr;
};

void ResolveD3D12ExecuteCommandLists(void*& out_addr) {
    out_addr = nullptr;

    ID3D12Device* d3d12_dev = nullptr;
    HRESULT hr = D3D12CreateDevice(
        nullptr,
        D3D_FEATURE_LEVEL_11_0,
        __uuidof(ID3D12Device),
        reinterpret_cast<void**>(&d3d12_dev));

    if (FAILED(hr)) {
        IDXGIFactory4* factory4 = nullptr;
        if (SUCCEEDED(CreateDXGIFactory1(__uuidof(IDXGIFactory4), reinterpret_cast<void**>(&factory4))) &&
            factory4 != nullptr) {
            IDXGIAdapter* warp_adapter = nullptr;
            if (SUCCEEDED(factory4->EnumWarpAdapter(__uuidof(IDXGIAdapter), reinterpret_cast<void**>(&warp_adapter))) &&
                warp_adapter != nullptr) {
                hr = D3D12CreateDevice(
                    warp_adapter,
                    D3D_FEATURE_LEVEL_11_0,
                    __uuidof(ID3D12Device),
                    reinterpret_cast<void**>(&d3d12_dev));
                warp_adapter->Release();
            }
            factory4->Release();
        }
    }

    if (SUCCEEDED(hr) && d3d12_dev != nullptr) {
        D3D12_COMMAND_QUEUE_DESC qdesc{};
        qdesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        qdesc.Flags = D3D12_COMMAND_QUEUE_FLAG_NONE;
        ID3D12CommandQueue* cmd_queue = nullptr;
        if (SUCCEEDED(d3d12_dev->CreateCommandQueue(
                &qdesc,
                __uuidof(ID3D12CommandQueue),
                reinterpret_cast<void**>(&cmd_queue))) &&
            cmd_queue != nullptr) {
            void** q_vtable = *reinterpret_cast<void***>(cmd_queue);
            // ID3D12CommandQueue::ExecuteCommandLists = vtable slot 10
            out_addr = q_vtable[10];
            cmd_queue->Release();
        }
        d3d12_dev->Release();
    }
}

bool ResolveDxgiVtable(DxgiVtableAddresses& out) {
    out = {};
    g_in_internal_create.store(true, std::memory_order_relaxed);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"ConsoleModeProDummyDxgiWnd";
    RegisterClassExW(&wc);

    HWND hwnd = CreateWindowExW(
        0,
        wc.lpszClassName,
        L"",
        WS_OVERLAPPEDWINDOW,
        0, 0, 100, 100,
        nullptr,
        nullptr,
        wc.hInstance,
        nullptr);
    if (hwnd == nullptr) {
        UnregisterClassW(wc.lpszClassName, wc.hInstance);
        g_in_internal_create.store(false, std::memory_order_relaxed);
        return false;
    }

    DXGI_SWAP_CHAIN_DESC sd{};
    sd.BufferCount = 2;
    sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = hwnd;
    sd.SampleDesc.Count = 1;
    sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;

    IDXGISwapChain* swap_chain = nullptr;
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    D3D_FEATURE_LEVEL feature_level = D3D_FEATURE_LEVEL_11_0;

    HRESULT hr = D3D11CreateDeviceAndSwapChain(
        nullptr,
        D3D_DRIVER_TYPE_HARDWARE,
        nullptr,
        0,
        nullptr,
        0,
        D3D11_SDK_VERSION,
        &sd,
        &swap_chain,
        &device,
        &feature_level,
        &context);

    if (FAILED(hr)) {
        hr = D3D11CreateDeviceAndSwapChain(
            nullptr,
            D3D_DRIVER_TYPE_WARP,
            nullptr,
            0,
            nullptr,
            0,
            D3D11_SDK_VERSION,
            &sd,
            &swap_chain,
            &device,
            &feature_level,
            &context);
    }

    if (SUCCEEDED(hr) && swap_chain != nullptr) {
        void** vtable = *reinterpret_cast<void***>(swap_chain);
        // IDXGISwapChain::Present = vtable slot 8, ResizeBuffers = vtable slot 13
        out.present = vtable[8];
        out.resize_buffers = vtable[13];

        IDXGISwapChain1* swap_chain1 = nullptr;
        if (SUCCEEDED(swap_chain->QueryInterface(__uuidof(IDXGISwapChain1), reinterpret_cast<void**>(&swap_chain1))) &&
            swap_chain1 != nullptr) {
            void** vtable1 = *reinterpret_cast<void***>(swap_chain1);
            // IDXGISwapChain1::Present1 = vtable slot 22
            out.present1 = vtable1[22];
            swap_chain1->Release();
        }

        IDXGIFactory* factory = nullptr;
        if (SUCCEEDED(swap_chain->GetParent(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory))) &&
            factory != nullptr) {
            void** factory_vtable = *reinterpret_cast<void***>(factory);
            // IDXGIFactory::CreateSwapChain = vtable slot 10
            out.create_swapchain = factory_vtable[10];

            IDXGIFactory2* factory2 = nullptr;
            if (SUCCEEDED(factory->QueryInterface(__uuidof(IDXGIFactory2), reinterpret_cast<void**>(&factory2))) &&
                factory2 != nullptr) {
                void** factory2_vtable = *reinterpret_cast<void***>(factory2);
                // IDXGIFactory2::CreateSwapChainForHwnd = vtable slot 15
                out.create_swapchain_for_hwnd = factory2_vtable[15];
                factory2->Release();
            }
            factory->Release();
        }
    }

    if (out.create_swapchain == nullptr) {
        IDXGIFactory2* factory2 = nullptr;
        if (SUCCEEDED(CreateDXGIFactory1(__uuidof(IDXGIFactory2), reinterpret_cast<void**>(&factory2))) &&
            factory2 != nullptr) {
            void** factory2_vtable = *reinterpret_cast<void***>(factory2);
            out.create_swapchain = factory2_vtable[10];
            out.create_swapchain_for_hwnd = factory2_vtable[15];
            factory2->Release();
        }
    }

    if (swap_chain != nullptr) swap_chain->Release();
    if (context != nullptr) context->Release();
    if (device != nullptr) device->Release();

    DestroyWindow(hwnd);
    UnregisterClassW(wc.lpszClassName, wc.hInstance);

    ResolveD3D12ExecuteCommandLists(out.d3d12_execute_command_lists);
    g_in_internal_create.store(false, std::memory_order_relaxed);

    return out.present != nullptr;
}

} // namespace

bool Initialize() {
    if (g_initialized.exchange(true)) {
        return true;
    }

    if (!hook_runtime::Initialize()) {
        g_initialized.store(false);
        return false;
    }

    DxgiVtableAddresses addrs{};
    if (!ResolveDxgiVtable(addrs)) {
        g_initialized.store(false);
        return false;
    }

    if (!hook_runtime::CreateAndEnableHook(
            addrs.present,
            reinterpret_cast<void*>(&HookedPresent),
            reinterpret_cast<void**>(&g_orig_present))) {
        g_initialized.store(false);
        return false;
    }

    if (addrs.resize_buffers != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.resize_buffers,
            reinterpret_cast<void*>(&HookedResizeBuffers),
            reinterpret_cast<void**>(&g_orig_resize_buffers));
    }

    if (addrs.present1 != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.present1,
            reinterpret_cast<void*>(&HookedPresent1),
            reinterpret_cast<void**>(&g_orig_present1));
    }

    if (addrs.create_swapchain != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.create_swapchain,
            reinterpret_cast<void*>(&HookedCreateSwapChain),
            reinterpret_cast<void**>(&g_orig_create_swapchain));
    }

    if (addrs.create_swapchain_for_hwnd != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.create_swapchain_for_hwnd,
            reinterpret_cast<void*>(&HookedCreateSwapChainForHwnd),
            reinterpret_cast<void**>(&g_orig_create_swapchain_for_hwnd));
    }

    if (addrs.d3d12_execute_command_lists != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.d3d12_execute_command_lists,
            reinterpret_cast<void*>(&HookedExecuteCommandLists),
            reinterpret_cast<void**>(&g_orig_execute_command_lists));
    }

    return true;
}

ScopedInternalDx12ExecuteGuard::ScopedInternalDx12ExecuteGuard() {
    if (!t_in_internal_dx12_execute) {
        t_in_internal_dx12_execute = true;
        active_ = true;
    }
}

ScopedInternalDx12ExecuteGuard::~ScopedInternalDx12ExecuteGuard() {
    if (active_) {
        t_in_internal_dx12_execute = false;
    }
}

ID3D12CommandQueue* ResolveD3D12CommandQueue(IDXGISwapChain* swap_chain, ID3D12Device* device) {
    return reinterpret_cast<ID3D12CommandQueue*>(
        GlobalDx12QueueRegistry().ResolveQueue(
            reinterpret_cast<uintptr_t>(swap_chain),
            reinterpret_cast<uintptr_t>(device),
            GetCurrentThreadId()));
}

void Shutdown() {
    if (!g_initialized.exchange(false)) {
        return;
    }

    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        for (auto& [swap_chain, info] : g_tracked_swapchains) {
            if (info.waitable_handle != nullptr) {
                CloseHandle(info.waitable_handle);
            }
        }
        g_tracked_swapchains.clear();
        g_tracked_swapchain_count.store(0, std::memory_order_release);
    }

    GlobalDx12QueueRegistry().Clear();
    g_dx12_registry_gen.fetch_add(1, std::memory_order_acq_rel);
}

} // namespace consolemode::dxgi_hook
