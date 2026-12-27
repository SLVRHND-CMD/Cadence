#include "d3d11_rri_hook.h"
#include "hook_runtime.h"
#include "cadence/rri_classifier.h"
#include "cadence/rri_graph.h"
#include "cadence/rri_model.h"
#include "cadence/rri_ring_buffer.h"

#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>

namespace cadence::d3d11_rri {
namespace {

// {4A2D8C1E-9B73-4F5A-A6D1-2E8C7B491031}
constexpr GUID kRriResourceNotifierGuid =
    { 0x4a2d8c1e, 0x9b73, 0x4f5a, { 0xa6, 0xd1, 0x2e, 0x8c, 0x7b, 0x49, 0x10, 0x31 } };
// {8E5C1B47-3D29-4A86-B904-6F1D2C3A7E52}
constexpr GUID kRriViewNotifierGuid =
    { 0x8e5c1b47, 0x3d29, 0x4a86, { 0xb9, 0x04, 0x6f, 0x1d, 0x2c, 0x3a, 0x7e, 0x52 } };

using CreateTexture2DFn = HRESULT(STDMETHODCALLTYPE*)(
    ID3D11Device*,
    const D3D11_TEXTURE2D_DESC*,
    const D3D11_SUBRESOURCE_DATA*,
    ID3D11Texture2D**);
using CreateShaderResourceViewFn = HRESULT(STDMETHODCALLTYPE*)(
    ID3D11Device*,
    ID3D11Resource*,
    const D3D11_SHADER_RESOURCE_VIEW_DESC*,
    ID3D11ShaderResourceView**);
using CreateUnorderedAccessViewFn = HRESULT(STDMETHODCALLTYPE*)(
    ID3D11Device*,
    ID3D11Resource*,
    const D3D11_UNORDERED_ACCESS_VIEW_DESC*,
    ID3D11UnorderedAccessView**);
using CreateRenderTargetViewFn = HRESULT(STDMETHODCALLTYPE*)(
    ID3D11Device*,
    ID3D11Resource*,
    const D3D11_RENDER_TARGET_VIEW_DESC*,
    ID3D11RenderTargetView**);
using CreateDepthStencilViewFn = HRESULT(STDMETHODCALLTYPE*)(
    ID3D11Device*,
    ID3D11Resource*,
    const D3D11_DEPTH_STENCIL_VIEW_DESC*,
    ID3D11DepthStencilView**);

using PSSetShaderResourcesFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    UINT,
    UINT,
    ID3D11ShaderResourceView* const*);
using OMSetRenderTargetsFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    UINT,
    ID3D11RenderTargetView* const*,
    ID3D11DepthStencilView*);
using OMSetRenderTargetsAndUAVsFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    UINT,
    ID3D11RenderTargetView* const*,
    ID3D11DepthStencilView*,
    UINT,
    UINT,
    ID3D11UnorderedAccessView* const*,
    const UINT*);
using ExecuteCommandListFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    ID3D11CommandList*,
    BOOL);
using CSSetShaderResourcesFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    UINT,
    UINT,
    ID3D11ShaderResourceView* const*);
using CSSetUnorderedAccessViewsFn = void(STDMETHODCALLTYPE*)(
    ID3D11DeviceContext*,
    UINT,
    UINT,
    ID3D11UnorderedAccessView* const*,
    const UINT*);

// Standard Windows SDK ID3D11Device / ID3D11DeviceContext vtable slot indices.
constexpr size_t kSlotCreateTexture2D = 5;
constexpr size_t kSlotCreateSRV = 7;
constexpr size_t kSlotCreateUAV = 8;
constexpr size_t kSlotCreateRTV = 9;
constexpr size_t kSlotCreateDSV = 10;

constexpr size_t kSlotPSSetShaderResources = 8;
constexpr size_t kSlotOMSetRenderTargets = 33;
constexpr size_t kSlotOMSetRenderTargetsAndUAVs = 34;
constexpr size_t kSlotExecuteCommandList = 58;
constexpr size_t kSlotCSSetShaderResources = 67;
constexpr size_t kSlotCSSetUnorderedAccessViews = 68;

thread_local bool t_in_rri_internal = false;

std::atomic<bool> g_hooks_installed{false};
std::atomic<bool> g_aggregator_running{false};
std::atomic<bool> g_shutting_down{false};
std::atomic<uint64_t> g_current_frame{0};
std::atomic<uintptr_t> g_last_backbuffer_ptr{0};

std::mutex g_init_mutex;
std::mutex g_ring_producer_mutex;
std::mutex g_graph_mutex;
std::mutex g_wake_mutex;
std::condition_variable g_wake_cv;
std::thread g_aggregator_thread;

rri::SpscRingBuffer<rri::RriEvent, 4096> g_event_ring;
rri::RriGraph g_graph;
uint64_t g_last_seen_dropped = 0;

CreateTexture2DFn g_orig_create_texture2d = nullptr;
CreateShaderResourceViewFn g_orig_create_srv = nullptr;
CreateUnorderedAccessViewFn g_orig_create_uav = nullptr;
CreateRenderTargetViewFn g_orig_create_rtv = nullptr;
CreateDepthStencilViewFn g_orig_create_dsv = nullptr;

PSSetShaderResourcesFn g_orig_ps_set_srvs = nullptr;
OMSetRenderTargetsFn g_orig_om_set_rts = nullptr;
OMSetRenderTargetsAndUAVsFn g_orig_om_set_rts_uavs = nullptr;
ExecuteCommandListFn g_orig_exec_cmd_list = nullptr;
CSSetShaderResourcesFn g_orig_cs_set_srvs = nullptr;
CSSetUnorderedAccessViewsFn g_orig_cs_set_uavs = nullptr;

void EnqueueEvent(const rri::RriEvent& ev) noexcept {
    if (g_shutting_down.load(std::memory_order_relaxed)) {
        return;
    }
    std::lock_guard<std::mutex> lock(g_ring_producer_mutex);
    g_event_ring.TryPush(ev);
}

class RriComDestructionNotifier final : public IUnknown {
public:
    using CallbackFn = void (*)(uintptr_t);

    RriComDestructionNotifier(uintptr_t target, CallbackFn cb) noexcept
        : target_(target), callback_(cb) {}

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
        return ref_count_.fetch_add(1u, std::memory_order_relaxed) + 1u;
    }

    ULONG STDMETHODCALLTYPE Release() override {
        const ULONG remaining = ref_count_.fetch_sub(1u, std::memory_order_acq_rel) - 1u;
        if (remaining == 0u) {
            if (callback_ != nullptr && target_ != 0u && !g_shutting_down.load(std::memory_order_relaxed)) {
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

void OnResourceDestroyed(uintptr_t ptr) {
    rri::RriEvent ev{};
    ev.kind = rri::EventKind::DestroyResource;
    ev.object_ptr = ptr;
    ev.frame_index = g_current_frame.load(std::memory_order_relaxed);
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

void OnViewDestroyed(uintptr_t ptr) {
    rri::RriEvent ev{};
    ev.kind = rri::EventKind::DestroyView;
    ev.object_ptr = ptr;
    ev.frame_index = g_current_frame.load(std::memory_order_relaxed);
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

void AttachResourceNotifier(ID3D11Resource* res) {
    if (res == nullptr) {
        return;
    }
    ScopedInternalGuard guard;
    IUnknown* existing = nullptr;
    UINT size = sizeof(existing);
    if (SUCCEEDED(res->GetPrivateData(kRriResourceNotifierGuid, &size, &existing)) && existing != nullptr) {
        existing->Release();
        return;
    }
    auto* notifier = new RriComDestructionNotifier(
        reinterpret_cast<uintptr_t>(res),
        &OnResourceDestroyed);
    res->SetPrivateDataInterface(kRriResourceNotifierGuid, notifier);
    notifier->Release();
}

void AttachViewNotifier(ID3D11DeviceChild* view) {
    if (view == nullptr) {
        return;
    }
    ScopedInternalGuard guard;
    IUnknown* existing = nullptr;
    UINT size = sizeof(existing);
    if (SUCCEEDED(view->GetPrivateData(kRriViewNotifierGuid, &size, &existing)) && existing != nullptr) {
        existing->Release();
        return;
    }
    auto* notifier = new RriComDestructionNotifier(
        reinterpret_cast<uintptr_t>(view),
        &OnViewDestroyed);
    view->SetPrivateDataInterface(kRriViewNotifierGuid, notifier);
    notifier->Release();
}

rri::ResourceDesc TranslateTex2DDesc(const D3D11_TEXTURE2D_DESC& d, bool is_backbuffer) noexcept {
    rri::ResourceDesc out{};
    out.width = d.Width;
    out.height = d.Height;
    out.depth = 1u;
    out.mip_levels = d.MipLevels;
    out.array_size = d.ArraySize;
    out.sample_count = d.SampleDesc.Count;
    out.dxgi_format = static_cast<uint32_t>(d.Format);
    out.bind_flags = d.BindFlags;
    out.usage = static_cast<uint32_t>(d.Usage);
    out.misc_flags = d.MiscFlags;
    out.dimension = rri::ResourceDimension::Texture2D;
    out.is_swapchain_backbuffer = is_backbuffer;
    return out;
}

void EmitViewCreate(
    ID3D11Device* device,
    ID3D11Resource* resource,
    ID3D11DeviceChild* view,
    rri::ViewKind kind,
    uint32_t dxgi_format) {
    if (view == nullptr) {
        return;
    }
    AttachViewNotifier(view);
    if (resource != nullptr) {
        AttachResourceNotifier(resource);
    }

    rri::RriEvent ev{};
    ev.kind = rri::EventKind::CreateView;
    ev.view_kind = kind;
    ev.dxgi_format = dxgi_format;
    ev.device_key = reinterpret_cast<uintptr_t>(device);
    ev.object_ptr = reinterpret_cast<uintptr_t>(view);
    ev.parent_ptr = reinterpret_cast<uintptr_t>(resource);
    ev.frame_index = g_current_frame.load(std::memory_order_relaxed);
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

void EmitBindEvent(
    ID3D11DeviceContext* ctx,
    void* view_or_resource,
    rri::BindingRole role,
    UINT slot_index) {
    if (view_or_resource == nullptr) {
        return;
    }
    rri::RriEvent ev{};
    ev.kind = rri::EventKind::BindAttachment;
    ev.binding_role = role;
    ev.slot_index = slot_index;
    ev.context_key = reinterpret_cast<uintptr_t>(ctx);
    ev.object_ptr = reinterpret_cast<uintptr_t>(view_or_resource);
    ev.frame_index = g_current_frame.load(std::memory_order_relaxed);
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

bool ShouldTrack() noexcept {
    return !t_in_rri_internal &&
           !g_shutting_down.load(std::memory_order_relaxed) &&
           hook_runtime::IsResourceInspectorEnabled();
}

HRESULT STDMETHODCALLTYPE HookedCreateTexture2D(
    ID3D11Device* self,
    const D3D11_TEXTURE2D_DESC* p_desc,
    const D3D11_SUBRESOURCE_DATA* p_initial_data,
    ID3D11Texture2D** pp_texture2d) {
    const HRESULT hr = g_orig_create_texture2d(self, p_desc, p_initial_data, pp_texture2d);
    if (SUCCEEDED(hr) && ShouldTrack() && p_desc != nullptr && pp_texture2d != nullptr && *pp_texture2d != nullptr) {
        AttachResourceNotifier(*pp_texture2d);
        rri::RriEvent ev{};
        ev.kind = rri::EventKind::CreateResource;
        ev.device_key = reinterpret_cast<uintptr_t>(self);
        ev.object_ptr = reinterpret_cast<uintptr_t>(*pp_texture2d);
        ev.frame_index = g_current_frame.load(std::memory_order_relaxed);
        ev.thread_id = GetCurrentThreadId();
        ev.desc = TranslateTex2DDesc(*p_desc, false);
        EnqueueEvent(ev);
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedCreateSRV(
    ID3D11Device* self,
    ID3D11Resource* p_resource,
    const D3D11_SHADER_RESOURCE_VIEW_DESC* p_desc,
    ID3D11ShaderResourceView** pp_srv) {
    const HRESULT hr = g_orig_create_srv(self, p_resource, p_desc, pp_srv);
    if (SUCCEEDED(hr) && ShouldTrack() && pp_srv != nullptr && *pp_srv != nullptr) {
        const uint32_t fmt = p_desc != nullptr ? static_cast<uint32_t>(p_desc->Format) : 0u;
        EmitViewCreate(self, p_resource, *pp_srv, rri::ViewKind::ShaderResourceView, fmt);
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedCreateUAV(
    ID3D11Device* self,
    ID3D11Resource* p_resource,
    const D3D11_UNORDERED_ACCESS_VIEW_DESC* p_desc,
    ID3D11UnorderedAccessView** pp_uav) {
    const HRESULT hr = g_orig_create_uav(self, p_resource, p_desc, pp_uav);
    if (SUCCEEDED(hr) && ShouldTrack() && pp_uav != nullptr && *pp_uav != nullptr) {
        const uint32_t fmt = p_desc != nullptr ? static_cast<uint32_t>(p_desc->Format) : 0u;
        EmitViewCreate(self, p_resource, *pp_uav, rri::ViewKind::UnorderedAccessView, fmt);
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedCreateRTV(
    ID3D11Device* self,
    ID3D11Resource* p_resource,
    const D3D11_RENDER_TARGET_VIEW_DESC* p_desc,
    ID3D11RenderTargetView** pp_rtv) {
    const HRESULT hr = g_orig_create_rtv(self, p_resource, p_desc, pp_rtv);
    if (SUCCEEDED(hr) && ShouldTrack() && pp_rtv != nullptr && *pp_rtv != nullptr) {
        const uint32_t fmt = p_desc != nullptr ? static_cast<uint32_t>(p_desc->Format) : 0u;
        EmitViewCreate(self, p_resource, *pp_rtv, rri::ViewKind::RenderTargetView, fmt);
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedCreateDSV(
    ID3D11Device* self,
    ID3D11Resource* p_resource,
    const D3D11_DEPTH_STENCIL_VIEW_DESC* p_desc,
    ID3D11DepthStencilView** pp_dsv) {
    const HRESULT hr = g_orig_create_dsv(self, p_resource, p_desc, pp_dsv);
    if (SUCCEEDED(hr) && ShouldTrack() && pp_dsv != nullptr && *pp_dsv != nullptr) {
        const uint32_t fmt = p_desc != nullptr ? static_cast<uint32_t>(p_desc->Format) : 0u;
        EmitViewCreate(self, p_resource, *pp_dsv, rri::ViewKind::DepthStencilView, fmt);
    }
    return hr;
}

void STDMETHODCALLTYPE HookedPSSetShaderResources(
    ID3D11DeviceContext* self,
    UINT start_slot,
    UINT num_views,
    ID3D11ShaderResourceView* const* pp_srvs) {
    if (ShouldTrack() && pp_srvs != nullptr && num_views > 0u) {
        const UINT count = num_views <= 16u ? num_views : 16u;
        for (UINT i = 0; i < count; ++i) {
            if (pp_srvs[i] != nullptr) {
                EmitBindEvent(self, pp_srvs[i], rri::BindingRole::ShaderResource, start_slot + i);
            }
        }
    }
    g_orig_ps_set_srvs(self, start_slot, num_views, pp_srvs);
}

void STDMETHODCALLTYPE HookedOMSetRenderTargets(
    ID3D11DeviceContext* self,
    UINT num_views,
    ID3D11RenderTargetView* const* pp_rtvs,
    ID3D11DepthStencilView* p_dsv) {
    if (ShouldTrack()) {
        if (pp_rtvs != nullptr && num_views > 0u) {
            const UINT count = num_views <= D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT
                ? num_views
                : D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;
            for (UINT i = 0; i < count; ++i) {
                if (pp_rtvs[i] != nullptr) {
                    EmitBindEvent(self, pp_rtvs[i], rri::BindingRole::ColorAttachment, i);
                }
            }
        }
        if (p_dsv != nullptr) {
            EmitBindEvent(self, p_dsv, rri::BindingRole::DepthStencilAttachment, 0u);
        }
    }
    g_orig_om_set_rts(self, num_views, pp_rtvs, p_dsv);
}

void STDMETHODCALLTYPE HookedOMSetRenderTargetsAndUAVs(
    ID3D11DeviceContext* self,
    UINT num_rtvs,
    ID3D11RenderTargetView* const* pp_rtvs,
    ID3D11DepthStencilView* p_dsv,
    UINT uav_start_slot,
    UINT num_uavs,
    ID3D11UnorderedAccessView* const* pp_uavs,
    const UINT* p_uav_initial_counts) {
    if (ShouldTrack()) {
        if (pp_rtvs != nullptr && num_rtvs > 0u) {
            const UINT count = num_rtvs <= D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT
                ? num_rtvs
                : D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT;
            for (UINT i = 0; i < count; ++i) {
                if (pp_rtvs[i] != nullptr) {
                    EmitBindEvent(self, pp_rtvs[i], rri::BindingRole::ColorAttachment, i);
                }
            }
        }
        if (p_dsv != nullptr) {
            EmitBindEvent(self, p_dsv, rri::BindingRole::DepthStencilAttachment, 0u);
        }
        if (pp_uavs != nullptr && num_uavs > 0u) {
            const UINT count = num_uavs <= D3D11_PS_CS_UAV_REGISTER_COUNT
                ? num_uavs
                : D3D11_PS_CS_UAV_REGISTER_COUNT;
            for (UINT i = 0; i < count; ++i) {
                if (pp_uavs[i] != nullptr) {
                    EmitBindEvent(self, pp_uavs[i], rri::BindingRole::UnorderedAccess, uav_start_slot + i);
                }
            }
        }
    }
    g_orig_om_set_rts_uavs(
        self,
        num_rtvs,
        pp_rtvs,
        p_dsv,
        uav_start_slot,
        num_uavs,
        pp_uavs,
        p_uav_initial_counts);
}

void STDMETHODCALLTYPE HookedExecuteCommandList(
    ID3D11DeviceContext* self,
    ID3D11CommandList* p_cmd_list,
    BOOL restore_context_state) {
    g_orig_exec_cmd_list(self, p_cmd_list, restore_context_state);
}

void STDMETHODCALLTYPE HookedCSSetShaderResources(
    ID3D11DeviceContext* self,
    UINT start_slot,
    UINT num_views,
    ID3D11ShaderResourceView* const* pp_srvs) {
    if (ShouldTrack() && pp_srvs != nullptr && num_views > 0u) {
        const UINT count = num_views <= 16u ? num_views : 16u;
        for (UINT i = 0; i < count; ++i) {
            if (pp_srvs[i] != nullptr) {
                EmitBindEvent(self, pp_srvs[i], rri::BindingRole::ShaderResource, start_slot + i);
            }
        }
    }
    g_orig_cs_set_srvs(self, start_slot, num_views, pp_srvs);
}

void STDMETHODCALLTYPE HookedCSSetUnorderedAccessViews(
    ID3D11DeviceContext* self,
    UINT start_slot,
    UINT num_uavs,
    ID3D11UnorderedAccessView* const* pp_uavs,
    const UINT* p_uav_initial_counts) {
    if (ShouldTrack() && pp_uavs != nullptr && num_uavs > 0u) {
        const UINT count = num_uavs <= D3D11_PS_CS_UAV_REGISTER_COUNT
            ? num_uavs
            : D3D11_PS_CS_UAV_REGISTER_COUNT;
        for (UINT i = 0; i < count; ++i) {
            if (pp_uavs[i] != nullptr) {
                EmitBindEvent(self, pp_uavs[i], rri::BindingRole::UnorderedAccess, start_slot + i);
            }
        }
    }
    g_orig_cs_set_uavs(self, start_slot, num_uavs, pp_uavs, p_uav_initial_counts);
}

void DrainEventsIntoGraph() {
    rri::RriEvent ev{};
    std::lock_guard<std::mutex> lock(g_graph_mutex);
    const uint64_t total_dropped = g_event_ring.DroppedCount();
    if (total_dropped > g_last_seen_dropped) {
        g_graph.AddDroppedEvents(total_dropped - g_last_seen_dropped);
        g_last_seen_dropped = total_dropped;
    }
    while (g_event_ring.TryPop(ev)) {
        g_graph.Ingest(ev);
    }
}

void AggregatorLoop() {
    std::unique_lock<std::mutex> wake_lock(g_wake_mutex);
    while (g_aggregator_running.load(std::memory_order_acquire)) {
        g_wake_cv.wait_for(wake_lock, std::chrono::milliseconds(16), []() {
            return !g_aggregator_running.load(std::memory_order_acquire);
        });
        wake_lock.unlock();
        DrainEventsIntoGraph();
        wake_lock.lock();
    }
}

void EnsureInstalled(ID3D11Device* device) {
    if (g_hooks_installed.load(std::memory_order_acquire) || device == nullptr) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_init_mutex);
    if (g_hooks_installed.load(std::memory_order_relaxed)) {
        return;
    }

    ScopedInternalGuard guard;
    ID3D11DeviceContext* imm_ctx = nullptr;
    device->GetImmediateContext(&imm_ctx);
    if (imm_ctx == nullptr) {
        return;
    }

    {
        std::lock_guard<std::mutex> glock(g_graph_mutex);
        // Lazy attach after device creation always marks the capture incomplete.
        g_graph.Reset(true);
        g_last_seen_dropped = 0u;
    }
    g_event_ring.Reset();

    void** dev_vtbl = *reinterpret_cast<void***>(device);
    void** ctx_vtbl = *reinterpret_cast<void***>(imm_ctx);

    hook_runtime::CreateAndEnableHook(
        dev_vtbl[kSlotCreateTexture2D],
        reinterpret_cast<void*>(&HookedCreateTexture2D),
        reinterpret_cast<void**>(&g_orig_create_texture2d));
    hook_runtime::CreateAndEnableHook(
        dev_vtbl[kSlotCreateSRV],
        reinterpret_cast<void*>(&HookedCreateSRV),
        reinterpret_cast<void**>(&g_orig_create_srv));
    hook_runtime::CreateAndEnableHook(
        dev_vtbl[kSlotCreateUAV],
        reinterpret_cast<void*>(&HookedCreateUAV),
        reinterpret_cast<void**>(&g_orig_create_uav));
    hook_runtime::CreateAndEnableHook(
        dev_vtbl[kSlotCreateRTV],
        reinterpret_cast<void*>(&HookedCreateRTV),
        reinterpret_cast<void**>(&g_orig_create_rtv));
    hook_runtime::CreateAndEnableHook(
        dev_vtbl[kSlotCreateDSV],
        reinterpret_cast<void*>(&HookedCreateDSV),
        reinterpret_cast<void**>(&g_orig_create_dsv));

    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotPSSetShaderResources],
        reinterpret_cast<void*>(&HookedPSSetShaderResources),
        reinterpret_cast<void**>(&g_orig_ps_set_srvs));
    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotOMSetRenderTargets],
        reinterpret_cast<void*>(&HookedOMSetRenderTargets),
        reinterpret_cast<void**>(&g_orig_om_set_rts));
    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotOMSetRenderTargetsAndUAVs],
        reinterpret_cast<void*>(&HookedOMSetRenderTargetsAndUAVs),
        reinterpret_cast<void**>(&g_orig_om_set_rts_uavs));
    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotExecuteCommandList],
        reinterpret_cast<void*>(&HookedExecuteCommandList),
        reinterpret_cast<void**>(&g_orig_exec_cmd_list));
    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotCSSetShaderResources],
        reinterpret_cast<void*>(&HookedCSSetShaderResources),
        reinterpret_cast<void**>(&g_orig_cs_set_srvs));
    hook_runtime::CreateAndEnableHook(
        ctx_vtbl[kSlotCSSetUnorderedAccessViews],
        reinterpret_cast<void*>(&HookedCSSetUnorderedAccessViews),
        reinterpret_cast<void**>(&g_orig_cs_set_uavs));

    imm_ctx->Release();

    g_shutting_down.store(false, std::memory_order_release);
    g_aggregator_running.store(true, std::memory_order_release);
    g_aggregator_thread = std::thread(&AggregatorLoop);
    g_hooks_installed.store(true, std::memory_order_release);
}

void RecordBackbuffer(IDXGISwapChain* swap_chain, ID3D11Device* device, uint64_t frame_index) {
    if (swap_chain == nullptr || device == nullptr) {
        return;
    }
    ScopedInternalGuard guard;
    ID3D11Texture2D* bb = nullptr;
    if (FAILED(swap_chain->GetBuffer(0u, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&bb))) || bb == nullptr) {
        return;
    }

    const uintptr_t bb_ptr = reinterpret_cast<uintptr_t>(bb);
    if (g_last_backbuffer_ptr.exchange(bb_ptr, std::memory_order_relaxed) != bb_ptr) {
        AttachResourceNotifier(bb);
        D3D11_TEXTURE2D_DESC desc{};
        bb->GetDesc(&desc);
        rri::RriEvent ev{};
        ev.kind = rri::EventKind::CreateResource;
        ev.device_key = reinterpret_cast<uintptr_t>(device);
        ev.object_ptr = bb_ptr;
        ev.frame_index = frame_index;
        ev.thread_id = GetCurrentThreadId();
        ev.desc = TranslateTex2DDesc(desc, true);
        EnqueueEvent(ev);
    }

    bb->Release();
}

} // namespace

ScopedInternalGuard::ScopedInternalGuard() noexcept {
    if (!t_in_rri_internal) {
        t_in_rri_internal = true;
        active_ = true;
    }
}

ScopedInternalGuard::~ScopedInternalGuard() noexcept {
    if (active_) {
        t_in_rri_internal = false;
    }
}

void OnD3D11Present(IDXGISwapChain* swap_chain, ID3D11Device* device, uint64_t frame_index) {
    if (g_shutting_down.load(std::memory_order_relaxed) || !hook_runtime::IsResourceInspectorEnabled()) {
        return;
    }

    EnsureInstalled(device);
    if (!g_hooks_installed.load(std::memory_order_acquire)) {
        return;
    }

    g_current_frame.store(frame_index, std::memory_order_relaxed);
    RecordBackbuffer(swap_chain, device, frame_index);

    rri::RriEvent ev{};
    ev.kind = rri::EventKind::SwapChainPresent;
    ev.device_key = reinterpret_cast<uintptr_t>(device);
    ev.frame_index = frame_index;
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

void OnSwapChainResize(uint64_t frame_index) {
    if (!g_hooks_installed.load(std::memory_order_acquire) || !hook_runtime::IsResourceInspectorEnabled()) {
        return;
    }
    g_last_backbuffer_ptr.store(0u, std::memory_order_relaxed);
    rri::RriEvent ev{};
    ev.kind = rri::EventKind::SwapChainResize;
    ev.frame_index = frame_index;
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

void OnDeviceLost(uint64_t frame_index) {
    if (!g_hooks_installed.load(std::memory_order_acquire)) {
        return;
    }
    rri::RriEvent ev{};
    ev.kind = rri::EventKind::DeviceLost;
    ev.frame_index = frame_index;
    ev.thread_id = GetCurrentThreadId();
    EnqueueEvent(ev);
}

bool ExportInventoryJson(std::string& out_json) {
    if (!g_hooks_installed.load(std::memory_order_acquire)) {
        out_json.clear();
        return false;
    }
    DrainEventsIntoGraph();
    rri::RriClassifier classifier;
    std::lock_guard<std::mutex> lock(g_graph_mutex);
    out_json = classifier.SerializeInventoryJson(g_graph, rri::GraphicsApiTag::DirectX11);
    return true;
}

void Shutdown() {
    g_shutting_down.store(true, std::memory_order_release);
    if (g_aggregator_running.exchange(false, std::memory_order_acq_rel)) {
        g_wake_cv.notify_all();
        if (g_aggregator_thread.joinable()) {
            g_aggregator_thread.join();
        }
    }
    std::lock_guard<std::mutex> lock(g_graph_mutex);
    g_graph.Reset(false);
    g_event_ring.Reset();
    g_last_backbuffer_ptr.store(0u, std::memory_order_relaxed);
    g_last_seen_dropped = 0u;
}

} // namespace cadence::d3d11_rri
