#include "dxgi_hook.h"
#include "d3d11_rri_hook.h"
#include "hook_runtime.h"
#include "overlay_renderer.h"
#include "cadence/dx12_queue_registry.h"
#include "cadence/gpu_timestamp_evaluator.h"
#include "cadence/swapchain_policy.h"

#include <windows.h>
#include <d3d11.h>
#include <d3d12.h>
#include <dxgi1_5.h>

#include <algorithm>
#include <atomic>
#include <memory>
#include <mutex>
#include <unordered_map>
#include <unordered_set>

namespace cadence::dxgi_hook {

namespace {

using PresentFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using ResizeBuffersFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using ResizeBuffers1Fn = HRESULT(STDMETHODCALLTYPE*)(
    IDXGISwapChain3*,
    UINT,
    UINT,
    UINT,
    DXGI_FORMAT,
    UINT,
    const UINT*,
    IUnknown* const*);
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

struct SwapChainTrackInfo;
void ReleaseTrackResources(SwapChainTrackInfo& info);

struct SwapChainTrackInfo {
    ipc::GraphicsApi api = ipc::GraphicsApi::Unknown;
    uint32_t injected_flags = 0;
    bool has_allow_tearing = false;
    bool flip_upgraded = false;
    bool owns_waitable_object = false;
    HANDLE waitable_handle = nullptr;
    bool notifier_attached = false;
    bool dx11_max_latency_applied = false;

    // Per-swapchain adaptive GPU completion sync (DX12 fence or DX11 event query ring)
    std::mutex dx12_sync_mutex;
    ID3D12CommandQueue* dx12_queue = nullptr;
    uintptr_t dx12_device_key = 0;
    ID3D12Fence* dx12_fence = nullptr;
    HANDLE dx12_fence_event = nullptr;
    uint64_t dx12_next_fence_value = 1;
    uint64_t dx12_prev_fence_value = 0;

    ID3D11Query* dx11_queries[2]{ nullptr, nullptr };
    bool dx11_query_pending[2]{ false, false };
    size_t dx11_query_slot = 0;

    // Opt-in 3-slot D3D11 disjoint+timestamp query ring (allocated only when FlagEnableGpuTimestamps is set)
    std::mutex dx11_ts_mutex;
    ID3D11Query* dx11_ts_disjoint[3]{ nullptr, nullptr, nullptr };
    ID3D11Query* dx11_ts_start[3]{ nullptr, nullptr, nullptr };
    ID3D11Query* dx11_ts_end[3]{ nullptr, nullptr, nullptr };
    bool dx11_ts_pending[3]{ false, false, false };
    size_t dx11_ts_slot = 0;
    int dx11_ts_active_slot = -1;

    // Opt-in 3-slot D3D12 timestamp query heap ring (allocated only when FlagEnableGpuTimestamps is set)
    std::mutex dx12_ts_mutex;
    ID3D12QueryHeap* dx12_ts_heap = nullptr;
    ID3D12Resource* dx12_ts_readback = nullptr;
    ID3D12CommandAllocator* dx12_ts_start_alloc[3]{ nullptr, nullptr, nullptr };
    ID3D12CommandAllocator* dx12_ts_end_alloc[3]{ nullptr, nullptr, nullptr };
    ID3D12GraphicsCommandList* dx12_ts_cmdlist = nullptr;
    ID3D12Fence* dx12_ts_fence = nullptr;
    HANDLE dx12_ts_fence_event = nullptr;
    uint64_t dx12_ts_fence_val = 0;
    uint64_t dx12_ts_slot_fence[3]{ 0, 0, 0 };
    bool dx12_ts_pending[3]{ false, false, false };
    size_t dx12_ts_slot = 0;
    int dx12_ts_active_slot = -1;

    SwapChainTrackInfo() = default;
    SwapChainTrackInfo(const SwapChainTrackInfo&) = delete;
    SwapChainTrackInfo& operator=(const SwapChainTrackInfo&) = delete;
    ~SwapChainTrackInfo() { ReleaseTrackResources(*this); }
};

PresentFn g_orig_present = nullptr;
ResizeBuffersFn g_orig_resize_buffers = nullptr;
ResizeBuffers1Fn g_orig_resize_buffers1 = nullptr;
Present1Fn g_orig_present1 = nullptr;
CreateSwapChainFn g_orig_create_swapchain = nullptr;
CreateSwapChainForHwndFn g_orig_create_swapchain_for_hwnd = nullptr;
ExecuteCommandListsFn g_orig_execute_command_lists = nullptr;

std::mutex g_track_mutex;
std::unordered_map<IDXGISwapChain*, std::shared_ptr<SwapChainTrackInfo>> g_tracked_swapchains;
std::unordered_set<IDXGISwapChain*> g_intercepted_swapchains;
std::atomic<size_t> g_tracked_swapchain_count{0};

std::atomic<bool> g_initialized{false};
std::atomic<bool> g_in_internal_create{false};
std::atomic<uint32_t> g_detected_api{static_cast<uint32_t>(ipc::GraphicsApi::Unknown)};
std::atomic<uint64_t> g_dx12_registry_gen{1};
std::atomic<uint64_t> g_rri_frame_counter{0};
thread_local bool t_in_internal_dx12_execute = false;
thread_local bool t_in_resize_buffers = false;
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

int64_t QpcToNs(int64_t qpc_ticks) {
    static const int64_t freq = []() {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f.QuadPart > 0 ? f.QuadPart : 1'000'000LL;
    }();
    if (qpc_ticks <= 0) {
        return 0;
    }
    const int64_t seconds = qpc_ticks / freq;
    const int64_t remainder = qpc_ticks % freq;
    return seconds * 1'000'000'000LL + (remainder * 1'000'000'000LL) / freq;
}

int64_t QueryNowQpcNs() {
    LARGE_INTEGER counter{};
    QueryPerformanceCounter(&counter);
    return QpcToNs(counter.QuadPart);
}

void ReleaseDx11TimestampQueries(SwapChainTrackInfo& info) {
    std::lock_guard<std::mutex> lock(info.dx11_ts_mutex);
    for (int i = 0; i < 3; ++i) {
        if (info.dx11_ts_disjoint[i] != nullptr) {
            info.dx11_ts_disjoint[i]->Release();
            info.dx11_ts_disjoint[i] = nullptr;
        }
        if (info.dx11_ts_start[i] != nullptr) {
            info.dx11_ts_start[i]->Release();
            info.dx11_ts_start[i] = nullptr;
        }
        if (info.dx11_ts_end[i] != nullptr) {
            info.dx11_ts_end[i]->Release();
            info.dx11_ts_end[i] = nullptr;
        }
        info.dx11_ts_pending[i] = false;
    }
    info.dx11_ts_slot = 0;
    info.dx11_ts_active_slot = -1;
}

bool EnsureDx11TimestampQueriesLocked(ID3D11Device* device, SwapChainTrackInfo& info) {
    if (info.dx11_ts_disjoint[0] != nullptr) {
        return true;
    }
    D3D11_QUERY_DESC disjoint_desc{ D3D11_QUERY_TIMESTAMP_DISJOINT, 0u };
    D3D11_QUERY_DESC ts_desc{ D3D11_QUERY_TIMESTAMP, 0u };
    for (int i = 0; i < 3; ++i) {
        if (FAILED(device->CreateQuery(&disjoint_desc, &info.dx11_ts_disjoint[i])) ||
            FAILED(device->CreateQuery(&ts_desc, &info.dx11_ts_start[i])) ||
            FAILED(device->CreateQuery(&ts_desc, &info.dx11_ts_end[i]))) {
            for (int j = 0; j < 3; ++j) {
                if (info.dx11_ts_disjoint[j] != nullptr) { info.dx11_ts_disjoint[j]->Release(); info.dx11_ts_disjoint[j] = nullptr; }
                if (info.dx11_ts_start[j] != nullptr) { info.dx11_ts_start[j]->Release(); info.dx11_ts_start[j] = nullptr; }
                if (info.dx11_ts_end[j] != nullptr) { info.dx11_ts_end[j]->Release(); info.dx11_ts_end[j] = nullptr; }
                info.dx11_ts_pending[j] = false;
            }
            return false;
        }
    }
    return true;
}

void CloseAndPollDx11TimestampBeforePresent(IDXGISwapChain* swap_chain, SwapChainTrackInfo& info) {
    if (swap_chain == nullptr) {
        return;
    }
    d3d11_rri::ScopedInternalGuard guard;
    ID3D11Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        return;
    }
    ID3D11DeviceContext* ctx = nullptr;
    dev->GetImmediateContext(&ctx);
    if (ctx != nullptr) {
        std::lock_guard<std::mutex> lock(info.dx11_ts_mutex);
        if (EnsureDx11TimestampQueriesLocked(dev, info)) {
            if (info.dx11_ts_active_slot >= 0 && info.dx11_ts_active_slot < 3) {
                const int active = info.dx11_ts_active_slot;
                ctx->End(info.dx11_ts_end[active]);
                ctx->End(info.dx11_ts_disjoint[active]);
                info.dx11_ts_pending[active] = true;
                info.dx11_ts_active_slot = -1;
            }

            const size_t poll_slot = (info.dx11_ts_slot + 1u) % 3u;
            if (info.dx11_ts_pending[poll_slot]) {
                D3D11_QUERY_DATA_TIMESTAMP_DISJOINT disjoint_data{};
                UINT64 start_tick = 0;
                UINT64 end_tick = 0;
                const HRESULT hr_dis = ctx->GetData(
                    info.dx11_ts_disjoint[poll_slot],
                    &disjoint_data,
                    sizeof(disjoint_data),
                    D3D11_ASYNC_GETDATA_DONOTFLUSH);
                const HRESULT hr_start = ctx->GetData(
                    info.dx11_ts_start[poll_slot],
                    &start_tick,
                    sizeof(start_tick),
                    D3D11_ASYNC_GETDATA_DONOTFLUSH);
                const HRESULT hr_end = ctx->GetData(
                    info.dx11_ts_end[poll_slot],
                    &end_tick,
                    sizeof(end_tick),
                    D3D11_ASYNC_GETDATA_DONOTFLUSH);

                if (hr_dis == S_OK && hr_start == S_OK && hr_end == S_OK) {
                    info.dx11_ts_pending[poll_slot] = false;
                    const gpu_timing::TimestampEvalResult eval = gpu_timing::EvaluateTimestampTicks(
                        start_tick,
                        end_tick,
                        disjoint_data.Frequency,
                        disjoint_data.Disjoint != FALSE);
                    hook_runtime::RecordGpuExecutionSample(eval.duration_us, eval.status);
                } else if (FAILED(hr_dis) || FAILED(hr_start) || FAILED(hr_end)) {
                    info.dx11_ts_pending[poll_slot] = false;
                    hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::Unavailable);
                }
            }
        } else {
            hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::Unavailable);
        }
        ctx->Release();
    }
    dev->Release();
}

void OpenDx11TimestampAfterPresent(IDXGISwapChain* swap_chain, SwapChainTrackInfo& info) {
    if (swap_chain == nullptr) {
        return;
    }
    d3d11_rri::ScopedInternalGuard guard;
    ID3D11Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        return;
    }
    ID3D11DeviceContext* ctx = nullptr;
    dev->GetImmediateContext(&ctx);
    if (ctx != nullptr) {
        std::lock_guard<std::mutex> lock(info.dx11_ts_mutex);
        if (EnsureDx11TimestampQueriesLocked(dev, info)) {
            const size_t slot = info.dx11_ts_slot;
            if (!info.dx11_ts_pending[slot]) {
                ctx->Begin(info.dx11_ts_disjoint[slot]);
                ctx->End(info.dx11_ts_start[slot]);
                info.dx11_ts_active_slot = static_cast<int>(slot);
                info.dx11_ts_slot = (slot + 1u) % 3u;
            }
        }
        ctx->Release();
    }
    dev->Release();
}

void ReleaseDx12TimestampResourcesLocked(SwapChainTrackInfo& info) {
    if (info.dx12_ts_cmdlist != nullptr) {
        info.dx12_ts_cmdlist->Release();
        info.dx12_ts_cmdlist = nullptr;
    }
    for (int i = 0; i < 3; ++i) {
        if (info.dx12_ts_start_alloc[i] != nullptr) {
            info.dx12_ts_start_alloc[i]->Release();
            info.dx12_ts_start_alloc[i] = nullptr;
        }
        if (info.dx12_ts_end_alloc[i] != nullptr) {
            info.dx12_ts_end_alloc[i]->Release();
            info.dx12_ts_end_alloc[i] = nullptr;
        }
        info.dx12_ts_slot_fence[i] = 0;
        info.dx12_ts_pending[i] = false;
    }
    if (info.dx12_ts_readback != nullptr) {
        info.dx12_ts_readback->Release();
        info.dx12_ts_readback = nullptr;
    }
    if (info.dx12_ts_heap != nullptr) {
        info.dx12_ts_heap->Release();
        info.dx12_ts_heap = nullptr;
    }
    if (info.dx12_ts_fence != nullptr) {
        info.dx12_ts_fence->Release();
        info.dx12_ts_fence = nullptr;
    }
    if (info.dx12_ts_fence_event != nullptr) {
        CloseHandle(info.dx12_ts_fence_event);
        info.dx12_ts_fence_event = nullptr;
    }
    info.dx12_ts_fence_val = 0;
    info.dx12_ts_slot = 0;
    info.dx12_ts_active_slot = -1;
}

void ReleaseDx12TimestampResources(SwapChainTrackInfo& info) {
    std::lock_guard<std::mutex> lock(info.dx12_ts_mutex);
    if (info.dx12_ts_fence != nullptr &&
        info.dx12_ts_fence_event != nullptr &&
        info.dx12_ts_fence_val > 0) {
        const UINT64 completed = info.dx12_ts_fence->GetCompletedValue();
        if (completed != UINT64_MAX && completed < info.dx12_ts_fence_val) {
            if (SUCCEEDED(info.dx12_ts_fence->SetEventOnCompletion(
                    info.dx12_ts_fence_val,
                    info.dx12_ts_fence_event))) {
                WaitForSingleObject(info.dx12_ts_fence_event, 200);
            }
        }
    }
    ReleaseDx12TimestampResourcesLocked(info);
}

bool EnsureDx12TimestampResourcesLocked(ID3D12Device* device, SwapChainTrackInfo& info) {
    if (info.dx12_ts_heap != nullptr) {
        return true;
    }

    D3D12_QUERY_HEAP_DESC heap_desc{};
    heap_desc.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
    heap_desc.Count = 6u;
    heap_desc.NodeMask = 0u;
    if (FAILED(device->CreateQueryHeap(&heap_desc, IID_PPV_ARGS(&info.dx12_ts_heap)))) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }

    D3D12_HEAP_PROPERTIES rb_heap{};
    rb_heap.Type = D3D12_HEAP_TYPE_READBACK;
    rb_heap.CPUPageProperty = D3D12_CPU_PAGE_PROPERTY_UNKNOWN;
    rb_heap.MemoryPoolPreference = D3D12_MEMORY_POOL_UNKNOWN;
    rb_heap.CreationNodeMask = 1u;
    rb_heap.VisibleNodeMask = 1u;

    D3D12_RESOURCE_DESC rb_desc{};
    rb_desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    rb_desc.Alignment = 0u;
    rb_desc.Width = 6u * sizeof(UINT64);
    rb_desc.Height = 1u;
    rb_desc.DepthOrArraySize = 1u;
    rb_desc.MipLevels = 1u;
    rb_desc.Format = DXGI_FORMAT_UNKNOWN;
    rb_desc.SampleDesc.Count = 1u;
    rb_desc.SampleDesc.Quality = 0u;
    rb_desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    rb_desc.Flags = D3D12_RESOURCE_FLAG_NONE;

    if (FAILED(device->CreateCommittedResource(
            &rb_heap,
            D3D12_HEAP_FLAG_NONE,
            &rb_desc,
            D3D12_RESOURCE_STATE_COPY_DEST,
            nullptr,
            IID_PPV_ARGS(&info.dx12_ts_readback)))) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }

    for (int i = 0; i < 3; ++i) {
        if (FAILED(device->CreateCommandAllocator(
                D3D12_COMMAND_LIST_TYPE_DIRECT,
                IID_PPV_ARGS(&info.dx12_ts_start_alloc[i]))) ||
            FAILED(device->CreateCommandAllocator(
                D3D12_COMMAND_LIST_TYPE_DIRECT,
                IID_PPV_ARGS(&info.dx12_ts_end_alloc[i])))) {
            ReleaseDx12TimestampResourcesLocked(info);
            return false;
        }
    }

    if (FAILED(device->CreateCommandList(
            0u,
            D3D12_COMMAND_LIST_TYPE_DIRECT,
            info.dx12_ts_start_alloc[0],
            nullptr,
            IID_PPV_ARGS(&info.dx12_ts_cmdlist)))) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }
    if (FAILED(info.dx12_ts_cmdlist->Close())) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }

    if (FAILED(device->CreateFence(0u, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&info.dx12_ts_fence)))) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }

    info.dx12_ts_fence_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (info.dx12_ts_fence_event == nullptr) {
        ReleaseDx12TimestampResourcesLocked(info);
        return false;
    }

    return true;
}

void CloseAndPollDx12TimestampBeforePresent(IDXGISwapChain* swap_chain, SwapChainTrackInfo& info) {
    if (swap_chain == nullptr) {
        return;
    }

    ID3D12CommandQueue* queue = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        if (info.dx12_queue != nullptr) {
            queue = info.dx12_queue;
            queue->AddRef();
        }
    }
    if (queue == nullptr) {
        hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::NotInstrumented);
        return;
    }

    ID3D12Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        queue->Release();
        hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::Unavailable);
        return;
    }

    {
        std::lock_guard<std::mutex> lock(info.dx12_ts_mutex);
        if (!EnsureDx12TimestampResourcesLocked(dev, info)) {
            hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::Unavailable);
        } else {
            const UINT64 completed = info.dx12_ts_fence->GetCompletedValue();
            if (completed == UINT64_MAX) {
                hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::DeviceRemoved);
            } else {
                const int active = info.dx12_ts_active_slot;
                if (active >= 0 && active < 3) {
                    const size_t active_idx = static_cast<size_t>(active);
                    if (!info.dx12_ts_pending[active_idx] && completed >= info.dx12_ts_slot_fence[active_idx]) {
                        if (SUCCEEDED(info.dx12_ts_end_alloc[active_idx]->Reset()) &&
                            SUCCEEDED(info.dx12_ts_cmdlist->Reset(info.dx12_ts_end_alloc[active_idx], nullptr))) {
                            info.dx12_ts_cmdlist->EndQuery(
                                info.dx12_ts_heap,
                                D3D12_QUERY_TYPE_TIMESTAMP,
                                static_cast<UINT>(active_idx * 2u + 1u));
                            info.dx12_ts_cmdlist->ResolveQueryData(
                                info.dx12_ts_heap,
                                D3D12_QUERY_TYPE_TIMESTAMP,
                                static_cast<UINT>(active_idx * 2u),
                                2u,
                                info.dx12_ts_readback,
                                static_cast<UINT64>(active_idx) * 2u * sizeof(UINT64));
                            if (SUCCEEDED(info.dx12_ts_cmdlist->Close())) {
                                ScopedInternalDx12ExecuteGuard exec_guard;
                                ID3D12CommandList* cmd_lists[1]{ info.dx12_ts_cmdlist };
                                queue->ExecuteCommandLists(1u, cmd_lists);
                                const UINT64 next_val = info.dx12_ts_fence_val + 1u;
                                if (SUCCEEDED(queue->Signal(info.dx12_ts_fence, next_val))) {
                                    info.dx12_ts_fence_val = next_val;
                                    info.dx12_ts_slot_fence[active_idx] = next_val;
                                    info.dx12_ts_pending[active_idx] = true;
                                }
                            }
                        }
                    }
                    info.dx12_ts_active_slot = -1;
                }

                const size_t poll_slot = (info.dx12_ts_slot + 1u) % 3u;
                if (info.dx12_ts_pending[poll_slot] && completed >= info.dx12_ts_slot_fence[poll_slot]) {
                    info.dx12_ts_pending[poll_slot] = false;
                    UINT64 freq = 0;
                    const HRESULT hr_freq = queue->GetTimestampFrequency(&freq);
                    D3D12_RANGE read_range{};
                    read_range.Begin = poll_slot * 2u * sizeof(UINT64);
                    read_range.End = (poll_slot * 2u + 2u) * sizeof(UINT64);
                    void* mapped = nullptr;
                    if (SUCCEEDED(hr_freq) &&
                        SUCCEEDED(info.dx12_ts_readback->Map(0u, &read_range, &mapped)) &&
                        mapped != nullptr) {
                        const auto* ticks = static_cast<const UINT64*>(mapped);
                        const UINT64 start_tick = ticks[poll_slot * 2u];
                        const UINT64 end_tick = ticks[poll_slot * 2u + 1u];
                        D3D12_RANGE write_range{ 0u, 0u };
                        info.dx12_ts_readback->Unmap(0u, &write_range);

                        const gpu_timing::TimestampEvalResult eval = gpu_timing::EvaluateTimestampTicks(
                            start_tick,
                            end_tick,
                            freq,
                            /*disjoint=*/false);
                        hook_runtime::RecordGpuExecutionSample(eval.duration_us, eval.status);
                    } else {
                        hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::Unavailable);
                    }
                }
            }
        }
    }

    dev->Release();
    queue->Release();
}

void OpenDx12TimestampAfterPresent(IDXGISwapChain* swap_chain, SwapChainTrackInfo& info) {
    if (swap_chain == nullptr) {
        return;
    }

    ID3D12CommandQueue* queue = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        if (info.dx12_queue != nullptr) {
            queue = info.dx12_queue;
            queue->AddRef();
        }
    }
    if (queue == nullptr) {
        return;
    }

    ID3D12Device* dev = nullptr;
    if (FAILED(swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) || dev == nullptr) {
        queue->Release();
        return;
    }

    {
        std::lock_guard<std::mutex> lock(info.dx12_ts_mutex);
        if (EnsureDx12TimestampResourcesLocked(dev, info)) {
            const UINT64 completed = info.dx12_ts_fence->GetCompletedValue();
            const size_t slot = info.dx12_ts_slot;
            if (completed != UINT64_MAX &&
                !info.dx12_ts_pending[slot] &&
                completed >= info.dx12_ts_slot_fence[slot]) {
                if (SUCCEEDED(info.dx12_ts_start_alloc[slot]->Reset()) &&
                    SUCCEEDED(info.dx12_ts_cmdlist->Reset(info.dx12_ts_start_alloc[slot], nullptr))) {
                    info.dx12_ts_cmdlist->EndQuery(
                        info.dx12_ts_heap,
                        D3D12_QUERY_TYPE_TIMESTAMP,
                        static_cast<UINT>(slot * 2u));
                    if (SUCCEEDED(info.dx12_ts_cmdlist->Close())) {
                        ScopedInternalDx12ExecuteGuard exec_guard;
                        ID3D12CommandList* cmd_lists[1]{ info.dx12_ts_cmdlist };
                        queue->ExecuteCommandLists(1u, cmd_lists);
                        info.dx12_ts_active_slot = static_cast<int>(slot);
                        info.dx12_ts_slot = (slot + 1u) % 3u;
                    }
                }
            }
        }
    }

    dev->Release();
    queue->Release();
}

void ReleaseTrackResources(SwapChainTrackInfo& info) {
    if (info.waitable_handle != nullptr) {
        CloseHandle(info.waitable_handle);
        info.waitable_handle = nullptr;
    }
    if (info.dx12_queue != nullptr) {
        info.dx12_queue->Release();
        info.dx12_queue = nullptr;
    }
    if (info.dx12_fence != nullptr) {
        info.dx12_fence->Release();
        info.dx12_fence = nullptr;
    }
    if (info.dx12_fence_event != nullptr) {
        CloseHandle(info.dx12_fence_event);
        info.dx12_fence_event = nullptr;
    }
    for (int i = 0; i < 2; ++i) {
        if (info.dx11_queries[i] != nullptr) {
            info.dx11_queries[i]->Release();
            info.dx11_queries[i] = nullptr;
        }
        info.dx11_query_pending[i] = false;
    }
    ReleaseDx11TimestampQueries(info);
    ReleaseDx12TimestampResources(info);
}

void OnTrackedSwapChainDestroyed(uintptr_t swap_chain_ptr) {
    auto* swap_chain = reinterpret_cast<IDXGISwapChain*>(swap_chain_ptr);
    GlobalDx12QueueRegistry().UnregisterSwapChain(swap_chain_ptr);

    std::shared_ptr<SwapChainTrackInfo> to_release;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        g_intercepted_swapchains.erase(swap_chain);
        auto it = g_tracked_swapchains.find(swap_chain);
        if (it != g_tracked_swapchains.end()) {
            to_release = std::move(it->second);
            g_tracked_swapchains.erase(it);
            g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
        }
    }
    // to_release destructs outside g_track_mutex once all active Present() holders finish.
}

void OnDx12CommandQueueDestroyed(uintptr_t queue_ptr) {
    GlobalDx12QueueRegistry().UnregisterCommandQueue(queue_ptr);
    g_dx12_registry_gen.fetch_add(1, std::memory_order_release);
    overlay::OnDx12CommandQueueDestroying(reinterpret_cast<void*>(queue_ptr));
}

void AttachSwapChainDestructionNotifier(IDXGISwapChain* swap_chain) {
    if (swap_chain == nullptr) {
        return;
    }
    IUnknown* existing = nullptr;
    UINT data_size = sizeof(existing);
    if (SUCCEEDED(swap_chain->GetPrivateData(kSwapChainDestructionNotifierGuid, &data_size, &existing)) &&
        existing != nullptr) {
        existing->Release();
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

bool IsDirectX12Device(IUnknown* device) {
    if (device == nullptr) {
        return false;
    }

    ID3D12CommandQueue* queue = nullptr;
    if (SUCCEEDED(device->QueryInterface(__uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&queue))) &&
        queue != nullptr) {
        queue->Release();
        return true;
    }

    ID3D12Device* d3d12_device = nullptr;
    if (SUCCEEDED(device->QueryInterface(__uuidof(ID3D12Device), reinterpret_cast<void**>(&d3d12_device))) &&
        d3d12_device != nullptr) {
        d3d12_device->Release();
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

                ID3D12CommandQueue* old_queue = nullptr;
                {
                    std::lock_guard<std::mutex> lock(g_track_mutex);
                    auto& entry = g_tracked_swapchains[swap_chain];
                    if (!entry) {
                        entry = std::make_shared<SwapChainTrackInfo>();
                        g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
                    }
                    entry->notifier_attached = true;
                    entry->dx12_device_key = reinterpret_cast<uintptr_t>(dev);
                    old_queue = entry->dx12_queue;
                    queue->AddRef();
                    entry->dx12_queue = queue;
                }
                if (old_queue != nullptr) {
                    old_queue->Release();
                }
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

    auto info = std::make_shared<SwapChainTrackInfo>();
    info->injected_flags = decision.injected_flags_mask;
    info->has_allow_tearing = (final_flags & policy::kDxgiFlagAllowTearing) != 0u;
    info->flip_upgraded = decision.use_flip_discard;
    info->owns_waitable_object = (decision.injected_flags_mask & policy::kDxgiFlagFrameLatencyWaitableObject) != 0u;

    if (info->owns_waitable_object) {
        IDXGISwapChain2* swap_chain2 = nullptr;
        if (SUCCEEDED(swap_chain->QueryInterface(__uuidof(IDXGISwapChain2), reinterpret_cast<void**>(&swap_chain2))) &&
            swap_chain2 != nullptr) {
            swap_chain2->SetMaximumFrameLatency(1);
            info->waitable_handle = swap_chain2->GetFrameLatencyWaitableObject();
            swap_chain2->Release();
        }
        if (info->waitable_handle == nullptr) {
            info->owns_waitable_object = false;
        }
    }

    uint32_t active_mask = 0;
    if (info->flip_upgraded) {
        active_mask |= ipc::FlagForceFlipModel;
    }
    if (info->has_allow_tearing) {
        active_mask |= ipc::FlagAllowTearing;
    }
    if (active_mask != 0u) {
        hook_runtime::AddActiveFlags(active_mask);
    }

    AttachSwapChainDestructionNotifier(swap_chain);
    info->notifier_attached = true;

    std::shared_ptr<SwapChainTrackInfo> old_info;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(swap_chain);
        if (it != g_tracked_swapchains.end()) {
            old_info = std::move(it->second);
            if (old_info) {
                info->dx12_device_key = old_info->dx12_device_key;
                if (old_info->dx12_queue != nullptr) {
                    old_info->dx12_queue->AddRef();
                    info->dx12_queue = old_info->dx12_queue;
                }
            }
        }
        g_tracked_swapchains[swap_chain] = std::move(info);
        g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
    }
    // old_info destructs outside g_track_mutex once all active Present() holders finish.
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

bool IsSwapChainFullscreen(IDXGISwapChain* self) {
    if (self == nullptr) {
        return false;
    }
    BOOL is_fullscreen = FALSE;
    self->GetFullscreenState(&is_fullscreen, nullptr);
    return is_fullscreen != FALSE;
}

void EnsureTrackedSwapChain(IDXGISwapChain* self, ipc::GraphicsApi api, bool want_gpu_fence) {
    if (self == nullptr) {
        return;
    }

    bool needs_insert = false;
    bool needs_notifier = false;
    bool needs_dx12_fence = false;
    bool needs_dx11_queries = false;
    bool needs_dx11_max_latency = false;
    bool owns_waitable = false;

    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it == g_tracked_swapchains.end() || !it->second) {
            needs_insert = true;
            needs_notifier = true;
        } else {
            needs_notifier = !it->second->notifier_attached;
            owns_waitable = it->second->owns_waitable_object;
            if (want_gpu_fence) {
                if (api == ipc::GraphicsApi::DirectX12) {
                    needs_dx12_fence = (it->second->dx12_fence == nullptr || it->second->dx12_fence_event == nullptr);
                } else if (api == ipc::GraphicsApi::DirectX11) {
                    needs_dx11_queries = (it->second->dx11_queries[0] == nullptr || it->second->dx11_queries[1] == nullptr);
                    needs_dx11_max_latency = !owns_waitable && !it->second->dx11_max_latency_applied;
                }
            }
        }
    }

    if (needs_insert) {
        auto info = std::make_shared<SwapChainTrackInfo>();
        info->api = api;
        DXGI_SWAP_CHAIN_DESC desc{};
        if (SUCCEEDED(self->GetDesc(&desc))) {
            info->has_allow_tearing = (desc.Flags & policy::kDxgiFlagAllowTearing) != 0u;
        }
        AttachSwapChainDestructionNotifier(self);
        info->notifier_attached = true;
        if (info->has_allow_tearing) {
            hook_runtime::AddActiveFlags(ipc::FlagAllowTearing);
        }

        {
            std::lock_guard<std::mutex> lock(g_track_mutex);
            auto& entry = g_tracked_swapchains[self];
            if (!entry) {
                entry = std::move(info);
                g_tracked_swapchain_count.store(g_tracked_swapchains.size(), std::memory_order_release);
            }
        }

        if (want_gpu_fence) {
            if (api == ipc::GraphicsApi::DirectX12) {
                needs_dx12_fence = true;
            } else if (api == ipc::GraphicsApi::DirectX11) {
                needs_dx11_queries = true;
                needs_dx11_max_latency = true;
            }
        }
        needs_notifier = false;
    }

    if (needs_notifier) {
        AttachSwapChainDestructionNotifier(self);
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end() && it->second) {
            it->second->notifier_attached = true;
        }
    }

    if (needs_dx12_fence) {
        ID3D12Device* dev = nullptr;
        if (SUCCEEDED(self->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&dev))) && dev != nullptr) {
            ID3D12Fence* fence = nullptr;
            HANDLE evt = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            if (evt != nullptr &&
                SUCCEEDED(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, __uuidof(ID3D12Fence), reinterpret_cast<void**>(&fence))) &&
                fence != nullptr) {
                std::lock_guard<std::mutex> lock(g_track_mutex);
                auto it = g_tracked_swapchains.find(self);
                if (it != g_tracked_swapchains.end() && it->second) {
                    if (it->second->dx12_device_key == 0) {
                        it->second->dx12_device_key = reinterpret_cast<uintptr_t>(dev);
                    }
                    if (it->second->dx12_fence == nullptr) {
                        it->second->dx12_fence = fence;
                        it->second->dx12_fence_event = evt;
                        fence = nullptr;
                        evt = nullptr;
                    }
                }
            }
            if (fence != nullptr) fence->Release();
            if (evt != nullptr) CloseHandle(evt);
            dev->Release();
        }
    }

    if (needs_dx11_queries || needs_dx11_max_latency) {
        ID3D11Device* dev = nullptr;
        if (SUCCEEDED(self->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) && dev != nullptr) {
            if (needs_dx11_max_latency) {
                IDXGIDevice1* dxgi_dev1 = nullptr;
                if (SUCCEEDED(dev->QueryInterface(__uuidof(IDXGIDevice1), reinterpret_cast<void**>(&dxgi_dev1))) &&
                    dxgi_dev1 != nullptr) {
                    dxgi_dev1->SetMaximumFrameLatency(1);
                    dxgi_dev1->Release();
                }
                std::lock_guard<std::mutex> lock(g_track_mutex);
                auto it = g_tracked_swapchains.find(self);
                if (it != g_tracked_swapchains.end() && it->second) {
                    it->second->dx11_max_latency_applied = true;
                }
            }

            if (needs_dx11_queries) {
                D3D11_QUERY_DESC qdesc{};
                qdesc.Query = D3D11_QUERY_EVENT;
                qdesc.MiscFlags = 0;
                ID3D11Query* q0 = nullptr;
                ID3D11Query* q1 = nullptr;
                if (SUCCEEDED(dev->CreateQuery(&qdesc, &q0)) && q0 != nullptr &&
                    SUCCEEDED(dev->CreateQuery(&qdesc, &q1)) && q1 != nullptr) {
                    std::lock_guard<std::mutex> lock(g_track_mutex);
                    auto it = g_tracked_swapchains.find(self);
                    if (it != g_tracked_swapchains.end() && it->second && it->second->dx11_queries[0] == nullptr) {
                        it->second->dx11_queries[0] = q0;
                        it->second->dx11_queries[1] = q1;
                        it->second->dx11_query_pending[0] = false;
                        it->second->dx11_query_pending[1] = false;
                        q0 = nullptr;
                        q1 = nullptr;
                    }
                }
                if (q0 != nullptr) q0->Release();
                if (q1 != nullptr) q1->Release();
            }
            dev->Release();
        }
    }
}

uint64_t RunBoundedGpuCompletionWait(IDXGISwapChain* self, ipc::GraphicsApi api, bool pipelined) {
    constexpr int64_t kMaxWaitNs = 50'000'000LL;
    const int64_t wait_start_ns = QueryNowQpcNs();
    const int64_t deadline_ns = wait_start_ns + kMaxWaitNs;

    std::shared_ptr<SwapChainTrackInfo> track;
    if (api == ipc::GraphicsApi::DirectX12) {
        ID3D12CommandQueue* queue = nullptr;
        ID3D12Fence* fence = nullptr;
        HANDLE fence_event = nullptr;
        uint64_t signal_val = 0;
        uint64_t wait_val = 0;

        {
            std::lock_guard<std::mutex> lock(g_track_mutex);
            auto it = g_tracked_swapchains.find(self);
            if (it == g_tracked_swapchains.end() || !it->second) {
                return 0;
            }
            track = it->second;
        }

        {
            std::lock_guard<std::mutex> sync_lock(track->dx12_sync_mutex);
            {
                std::lock_guard<std::mutex> lock(g_track_mutex);
                if (track->dx12_queue == nullptr ||
                    track->dx12_fence == nullptr ||
                    track->dx12_fence_event == nullptr) {
                    return 0;
                }
                queue = track->dx12_queue;
                queue->AddRef();
                fence = track->dx12_fence;
                fence->AddRef();
                fence_event = track->dx12_fence_event;
                signal_val = track->dx12_next_fence_value;
                wait_val = pipelined ? track->dx12_prev_fence_value : signal_val;
            }

            {
                ScopedInternalDx12ExecuteGuard exec_guard;
                if (fence->GetCompletedValue() == UINT64_MAX) {
                    fence->Release();
                    queue->Release();
                    return 0;
                }
                if (SUCCEEDED(queue->Signal(fence, signal_val))) {
                    {
                        std::lock_guard<std::mutex> lock(g_track_mutex);
                        if (track->dx12_next_fence_value <= signal_val) {
                            track->dx12_next_fence_value = signal_val + 1;
                        }
                        if (track->dx12_prev_fence_value < signal_val) {
                            track->dx12_prev_fence_value = signal_val;
                        }
                    }
                    if (wait_val > 0) {
                        UINT64 completed = fence->GetCompletedValue();
                        if (completed < wait_val && completed != UINT64_MAX &&
                            SUCCEEDED(fence->SetEventOnCompletion(wait_val, fence_event))) {
                            while (true) {
                                completed = fence->GetCompletedValue();
                                if (completed >= wait_val || completed == UINT64_MAX) {
                                    break;
                                }
                                const int64_t remaining_ns = deadline_ns - QueryNowQpcNs();
                                if (remaining_ns <= 0) {
                                    break;
                                }
                                const DWORD remaining_ms = static_cast<DWORD>(
                                    std::max<int64_t>(1, (remaining_ns + 999'999LL) / 1'000'000LL));
                                const DWORD wait_rc = WaitForSingleObjectEx(fence_event, remaining_ms, FALSE);
                                if (wait_rc == WAIT_TIMEOUT || wait_rc == WAIT_FAILED) {
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            fence->Release();
            queue->Release();
        }
    } else if (api == ipc::GraphicsApi::DirectX11) {
        ID3D11Query* current_q = nullptr;
        ID3D11Query* wait_q = nullptr;
        size_t cur_idx = 0;
        size_t prev_idx = 0;
        bool wait_pending = false;

        {
            std::lock_guard<std::mutex> lock(g_track_mutex);
            auto it = g_tracked_swapchains.find(self);
            if (it == g_tracked_swapchains.end() || !it->second ||
                it->second->dx11_queries[0] == nullptr ||
                it->second->dx11_queries[1] == nullptr) {
                return 0;
            }
            track = it->second;
            cur_idx = track->dx11_query_slot & 1u;
            prev_idx = (cur_idx + 1u) & 1u;
            current_q = track->dx11_queries[cur_idx];
            current_q->AddRef();

            if (pipelined) {
                wait_q = track->dx11_queries[prev_idx];
                wait_pending = track->dx11_query_pending[prev_idx];
            } else {
                wait_q = current_q;
                wait_pending = true;
            }
            if (wait_q != nullptr) {
                wait_q->AddRef();
            }
        }

        ID3D11Device* dev = nullptr;
        if (SUCCEEDED(self->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&dev))) && dev != nullptr) {
            ID3D11DeviceContext* ctx = nullptr;
            dev->GetImmediateContext(&ctx);
            if (ctx != nullptr) {
                ctx->End(current_q);
                {
                    std::lock_guard<std::mutex> lock(g_track_mutex);
                    track->dx11_query_pending[cur_idx] = true;
                    track->dx11_query_slot = prev_idx;
                }
                ctx->Flush();
                if (wait_pending && wait_q != nullptr) {
                    BOOL completed = FALSE;
                    int spins = 0;
                    while (true) {
                        const HRESULT hr = ctx->GetData(wait_q, &completed, sizeof(completed), 0);
                        if (hr == S_OK && completed != FALSE) {
                            break;
                        }
                        if (FAILED(hr)) {
                            break;
                        }
                        if (QueryNowQpcNs() >= deadline_ns) {
                            break;
                        }
                        if (++spins < 64) {
                            YieldProcessor();
                        } else {
                            Sleep(1);
                        }
                    }
                }
                ctx->Release();
            }
            dev->Release();
        }

        if (wait_q != nullptr) wait_q->Release();
        current_q->Release();
    }

    const int64_t elapsed_ns = QueryNowQpcNs() - wait_start_ns;
    return elapsed_ns > 0 ? static_cast<uint64_t>(elapsed_ns / 1000LL) : 0u;
}

UINT ComputePresentFlagsForSync(
    UINT effective_sync_interval,
    UINT raw_flags,
    bool has_allow_tearing,
    bool is_fullscreen,
    bool want_vrr_mode,
    bool want_allow_tearing) {
    UINT out_flags = raw_flags;
    if (effective_sync_interval != 0u) {
        out_flags &= ~policy::kDxgiPresentAllowTearing;
        return out_flags;
    }

    if ((want_vrr_mode || want_allow_tearing) &&
        policy::ShouldInjectPresentTearing(
            effective_sync_interval,
            out_flags,
            has_allow_tearing,
            is_fullscreen,
            want_allow_tearing)) {
        out_flags |= DXGI_PRESENT_ALLOW_TEARING;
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
    // 1. Skip DXGI_PRESENT_TEST and nested Present calls.
    const bool is_present_test = (flags & policy::kDxgiPresentTest) != 0u;
    if (is_present_test || depth_before > 0) {
        return call_original_present(sync_interval, flags);
    }

    ipc::GraphicsApi api = ipc::GraphicsApi::Unknown;
    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end() && it->second) {
            api = it->second->api;
        }
    }
    if (api == ipc::GraphicsApi::Unknown) {
        api = DetectSwapChainApi(self);
        if (api != ipc::GraphicsApi::Unknown) {
            g_detected_api.store(static_cast<uint32_t>(api), std::memory_order_relaxed);
            std::lock_guard<std::mutex> lock(g_track_mutex);
            auto it = g_tracked_swapchains.find(self);
            if (it != g_tracked_swapchains.end() && it->second) {
                it->second->api = api;
            }
        }
    }

    const bool dxgi_can_process = hook_runtime::CanProcessPresent(api, depth_before);
    const bool want_gpu_fence = dxgi_can_process && hook_runtime::WantGpuFencePacing();
    const bool is_fg_interpolated = dxgi_can_process && hook_runtime::ShouldSkipPresentForFrameGen();

    // 2. Lazily initialize tracking/GPU sync for late-attached swapchains.
    EnsureTrackedSwapChain(self, api, want_gpu_fence);

    std::shared_ptr<SwapChainTrackInfo> track;
    HANDLE owned_waitable = nullptr;
    bool has_allow_tearing = false;
    bool flip_upgraded = false;
    bool swapchain_intercepted = false;
    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        swapchain_intercepted = g_intercepted_swapchains.find(self) != g_intercepted_swapchains.end();
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end() && it->second) {
            track = it->second;
            if (track->owns_waitable_object) {
                owned_waitable = track->waitable_handle;
            }
            has_allow_tearing = track->has_allow_tearing;
            flip_upgraded = track->flip_upgraded;
        }
    }

    // 3. Bounded adaptive GPU completion wait before Pace() so VRR flips align with finished GPU work.
    uint64_t gpu_wait_us = 0;
    if (dxgi_can_process && want_gpu_fence && !is_fg_interpolated) {
        const bool pipelined = hook_runtime::UsePipelinedGpuSync();
        gpu_wait_us = RunBoundedGpuCompletionWait(self, api, pipelined);
    }

    // 3b. Opt-in non-blocking D3D11/D3D12 GPU execution timestamp queries (strictly separate from GPU wait).
    const bool want_gpu_timestamps = dxgi_can_process && hook_runtime::WantGpuTimestamps();
    if (dxgi_can_process) {
        if (!want_gpu_timestamps) {
            const ipc::GpuExecStatusCode off_status =
                (api == ipc::GraphicsApi::DirectX11 || api == ipc::GraphicsApi::DirectX12)
                    ? ipc::GpuExecStatusCode::NotInstrumented
                    : ipc::GpuExecStatusCode::Unsupported;
            hook_runtime::RecordGpuExecutionSample(0u, off_status);
        } else if (api == ipc::GraphicsApi::DirectX11 && track && !is_fg_interpolated) {
            CloseAndPollDx11TimestampBeforePresent(self, *track);
        } else if (api == ipc::GraphicsApi::DirectX12 && track && !is_fg_interpolated) {
            CloseAndPollDx12TimestampBeforePresent(self, *track);
        }
    }

    // 4. Pace at the Present() boundary and render overlay.
    bool dxgi_processed = false;
    if (dxgi_can_process) {
        DxgiOverlayContext cb_ctx{ self, api };
        d3d11_rri::ScopedInternalGuard rri_overlay_guard;
        dxgi_processed = hook_runtime::ProcessPresentBoundary(
            api,
            depth_before,
            &DxgiOverlayCallback,
            &cb_ctx,
            gpu_wait_us,
            is_fg_interpolated);
    }

    // 4b. Opt-in read-only D3D11 Render Resource Inspector notification (zero-cost when disabled).
    if (api == ipc::GraphicsApi::DirectX11 && self != nullptr && hook_runtime::IsResourceInspectorEnabled()) {
        d3d11_rri::ScopedInternalGuard rri_present_guard;
        ID3D11Device* rri_dev = nullptr;
        if (SUCCEEDED(self->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&rri_dev))) &&
            rri_dev != nullptr) {
            const uint64_t rri_frame = g_rri_frame_counter.fetch_add(1u, std::memory_order_relaxed) + 1u;
            d3d11_rri::OnD3D11Present(self, rri_dev, rri_frame);
            rri_dev->Release();
        }
    }

    // 5. Compute effective SyncInterval and tearing flag.
    const bool want_vrr_mode = hook_runtime::WantVrrMode();
    const bool want_allow_tearing = hook_runtime::WantAllowTearing();
    const bool is_fullscreen = IsSwapChainFullscreen(self);
    const UINT effective_sync_interval = policy::ComputeEffectiveSyncInterval(
        sync_interval,
        hook_runtime::TargetSyncInterval(),
        want_vrr_mode,
        want_allow_tearing,
        has_allow_tearing,
        is_fullscreen,
        flags);
    const UINT final_flags = ComputePresentFlagsForSync(
        effective_sync_interval,
        flags,
        has_allow_tearing,
        is_fullscreen,
        want_vrr_mode,
        want_allow_tearing);

    // 6. Call original Present() (preserving DX11 flip-upgrade OM RTV save/restore).
    HRESULT hr = S_OK;
    bool presented = false;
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

                hr = call_original_present(effective_sync_interval, final_flags);
                presented = true;

                {
                    d3d11_rri::ScopedInternalGuard rri_restore_guard;
                    ctx->OMSetRenderTargets(D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT, saved_rtvs, saved_dsv);
                }
                for (auto* rtv : saved_rtvs) {
                    if (rtv != nullptr) {
                        rtv->Release();
                    }
                }
                if (saved_dsv != nullptr) {
                    saved_dsv->Release();
                }
                ctx->Release();
            }
            d3d11_dev->Release();
        }
    }
    if (!presented) {
        hr = call_original_present(effective_sync_interval, final_flags);
    }

    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
        if (want_gpu_timestamps) {
            if (dxgi_processed) {
                hook_runtime::RecordGpuExecutionSample(0u, ipc::GpuExecStatusCode::DeviceRemoved);
            }
            if (track) {
                ReleaseDx11TimestampQueries(*track);
                ReleaseDx12TimestampResources(*track);
            }
        }
        if (hook_runtime::IsResourceInspectorEnabled()) {
            d3d11_rri::OnDeviceLost(g_rri_frame_counter.load(std::memory_order_relaxed));
        }
    } else if (dxgi_processed && want_gpu_timestamps && api == ipc::GraphicsApi::DirectX11 && track && !is_fg_interpolated) {
        OpenDx11TimestampAfterPresent(self, *track);
    } else if (dxgi_processed && want_gpu_timestamps && api == ipc::GraphicsApi::DirectX12 && track && !is_fg_interpolated) {
        OpenDx12TimestampAfterPresent(self, *track);
    }

    if (dxgi_processed) {
        // 7. Record active SyncInterval and read-only presentation diagnostics.
        hook_runtime::SetActiveSyncInterval(effective_sync_interval);
        {
            uint32_t diag_flags = ipc::PresentDiagHasSample;
            if (swapchain_intercepted) {
                diag_flags |= ipc::PresentDiagSwapChainIntercepted;
            }
            if (has_allow_tearing) {
                diag_flags |= ipc::PresentDiagSwapChainAllowTearing;
            }
            if ((final_flags & policy::kDxgiPresentAllowTearing) != 0u) {
                diag_flags |= ipc::PresentDiagPresentAllowTearing;
            }
            if (is_fullscreen) {
                diag_flags |= ipc::PresentDiagExclusiveFullscreen;
            }
            if (owned_waitable != nullptr) {
                diag_flags |= ipc::PresentDiagWaitableSwapChainActive;
            }
            if (flip_upgraded) {
                diag_flags |= ipc::PresentDiagFlipUpgraded;
            }
            hook_runtime::SetPresentDiagnostics(diag_flags, sync_interval);
        }

        // 8. Sample real hardware scanout statistics (fallback to post-Present QPC timestamp).
        if (!is_fg_interpolated && self != nullptr) {
            DXGI_FRAME_STATISTICS stats{};
            const HRESULT stats_hr = self->GetFrameStatistics(&stats);
            if (SUCCEEDED(stats_hr) && stats.SyncQPCTime.QuadPart > 0) {
                hook_runtime::RecordScanoutSample(QpcToNs(stats.SyncQPCTime.QuadPart), stats.PresentRefreshCount, true);
            } else {
                hook_runtime::RecordScanoutSample(QueryNowQpcNs(), 0u, false);
            }
        }
    }

    // 9. Always wait on owned waitable handle post-Present() so DXGI queue throttling stays intact
    //    and fresh input is sampled right before the next frame renders.
    if (owned_waitable != nullptr) {
        WaitForSingleObjectEx(owned_waitable, 50, FALSE);
        hook_runtime::MarkFrameWorkStart();
    }

    return hr;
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
                    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
                        const uintptr_t dev_key = reinterpret_cast<uintptr_t>(dev);
                        std::lock_guard<std::mutex> lock(g_track_mutex);
                        for (auto& [sc, info] : g_tracked_swapchains) {
                            if (info && info->dx12_device_key == dev_key && info->dx12_queue == nullptr) {
                                self->AddRef();
                                info->dx12_queue = self;
                            }
                        }
                    }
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

struct ScopedResizeBuffersGuard {
    bool active = false;
    ScopedResizeBuffersGuard() {
        if (!t_in_resize_buffers) {
            t_in_resize_buffers = true;
            active = true;
        }
    }
    ~ScopedResizeBuffersGuard() {
        if (active) {
            t_in_resize_buffers = false;
        }
    }
};

void PrepareResizeBuffers(
    IDXGISwapChain* self,
    UINT buffer_count,
    UINT swap_chain_flags,
    UINT& out_buffer_count,
    UINT& out_merged_flags) {
    hook_runtime::ResetPacer();

    overlay::OnBeforeResizeBuffers(self);

    uint32_t injected_flags = 0;
    bool flip_upgraded = false;
    std::shared_ptr<SwapChainTrackInfo> track_to_reset;
    if (g_tracked_swapchain_count.load(std::memory_order_acquire) != 0) {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        auto it = g_tracked_swapchains.find(self);
        if (it != g_tracked_swapchains.end() && it->second) {
            injected_flags = it->second->injected_flags;
            flip_upgraded = it->second->flip_upgraded;
            track_to_reset = it->second;
        }
    }
    if (track_to_reset) {
        ReleaseDx11TimestampQueries(*track_to_reset);
        ReleaseDx12TimestampResources(*track_to_reset);
    }

    out_buffer_count = buffer_count;
    if (flip_upgraded && out_buffer_count == 1u) {
        out_buffer_count = 2u;
    }

    out_merged_flags = policy::ComputeResizeBuffersFlags(swap_chain_flags, injected_flags);
}

HRESULT STDMETHODCALLTYPE HookedResizeBuffers(
    IDXGISwapChain* self,
    UINT buffer_count,
    UINT width,
    UINT height,
    DXGI_FORMAT new_format,
    UINT swap_chain_flags) {
    if (t_in_resize_buffers) {
        return g_orig_resize_buffers(self, buffer_count, width, height, new_format, swap_chain_flags);
    }

    ScopedResizeBuffersGuard guard;
    UINT effective_buffer_count = buffer_count;
    UINT merged_flags = swap_chain_flags;
    PrepareResizeBuffers(self, buffer_count, swap_chain_flags, effective_buffer_count, merged_flags);
    if (hook_runtime::IsResourceInspectorEnabled()) {
        d3d11_rri::OnSwapChainResize(g_rri_frame_counter.load(std::memory_order_relaxed));
    }
    return g_orig_resize_buffers(self, effective_buffer_count, width, height, new_format, merged_flags);
}

HRESULT STDMETHODCALLTYPE HookedResizeBuffers1(
    IDXGISwapChain3* self,
    UINT buffer_count,
    UINT width,
    UINT height,
    DXGI_FORMAT new_format,
    UINT swap_chain_flags,
    const UINT* p_creation_node_mask,
    IUnknown* const* pp_present_queue) {
    if (t_in_resize_buffers) {
        return g_orig_resize_buffers1(
            self,
            buffer_count,
            width,
            height,
            new_format,
            swap_chain_flags,
            p_creation_node_mask,
            pp_present_queue);
    }

    ScopedResizeBuffersGuard guard;
    UINT effective_buffer_count = buffer_count;
    UINT merged_flags = swap_chain_flags;
    PrepareResizeBuffers(self, buffer_count, swap_chain_flags, effective_buffer_count, merged_flags);
    if (hook_runtime::IsResourceInspectorEnabled()) {
        d3d11_rri::OnSwapChainResize(g_rri_frame_counter.load(std::memory_order_relaxed));
    }
    const HRESULT hr = g_orig_resize_buffers1(
        self,
        effective_buffer_count,
        width,
        height,
        new_format,
        merged_flags,
        p_creation_node_mask,
        pp_present_queue);
    if (SUCCEEDED(hr) && pp_present_queue != nullptr && effective_buffer_count > 0 && pp_present_queue[0] != nullptr) {
        TryRegisterD3D12SwapChainQueue(self, pp_present_queue[0]);
    }
    return hr;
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
            {
                std::lock_guard<std::mutex> lock(g_track_mutex);
                g_intercepted_swapchains.insert(*ppSwapChain);
            }
            TryRegisterD3D12SwapChainQueue(*ppSwapChain, pDevice);
        }
        return hr;
    };

    if (t_in_create_swapchain || pDevice == nullptr || pDesc == nullptr || ppSwapChain == nullptr) {
        return call_and_register(pDesc);
    }

    ScopedCreateGuard guard;

    const HookConfigSnapshot cfg = hook_runtime::ReadConfigSnapshot();
    const bool is_dx11 = IsDirectX11Device(pDevice);
    const bool is_dx12 = !is_dx11 && IsDirectX12Device(pDevice);
    if (!cfg.applies_to_this_process || (!is_dx11 && !is_dx12)) {
        return call_and_register(pDesc);
    }

    bool is_srgb = false;
    const bool flip_compatible = IsFlipCompatibleFormat(pDesc->BufferDesc.Format, is_srgb);
    const bool current_is_flip = pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL ||
                                 pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_DISCARD;

    policy::SwapChainUpgradeRequest req{};
    req.is_dx11 = is_dx11;
    req.is_dx12 = is_dx12;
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
            {
                std::lock_guard<std::mutex> lock(g_track_mutex);
                g_intercepted_swapchains.insert(*ppSwapChain);
            }
            TryRegisterD3D12SwapChainQueue(*ppSwapChain, pDevice);
        }
        return hr;
    };

    if (t_in_create_swapchain || pDevice == nullptr || pDesc == nullptr || ppSwapChain == nullptr) {
        return call_and_register(pDesc);
    }

    ScopedCreateGuard guard;

    const HookConfigSnapshot cfg = hook_runtime::ReadConfigSnapshot();
    const bool is_dx11 = IsDirectX11Device(pDevice);
    const bool is_dx12 = !is_dx11 && IsDirectX12Device(pDevice);
    if (!cfg.applies_to_this_process || (!is_dx11 && !is_dx12)) {
        return call_and_register(pDesc);
    }

    bool is_srgb = false;
    const bool flip_compatible = IsFlipCompatibleFormat(pDesc->Format, is_srgb);
    const bool current_is_flip = pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL ||
                                 pDesc->SwapEffect == DXGI_SWAP_EFFECT_FLIP_DISCARD;
    const bool windowed = (pFullscreenDesc == nullptr) || (pFullscreenDesc->Windowed != FALSE);

    policy::SwapChainUpgradeRequest req{};
    req.is_dx11 = is_dx11;
    req.is_dx12 = is_dx12;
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
    void* resize_buffers1 = nullptr;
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
    d3d11_rri::ScopedInternalGuard rri_dummy_guard;
    g_in_internal_create.store(true, std::memory_order_relaxed);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"CadenceDummyDxgiWnd";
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

        IDXGISwapChain3* swap_chain3 = nullptr;
        if (SUCCEEDED(swap_chain->QueryInterface(__uuidof(IDXGISwapChain3), reinterpret_cast<void**>(&swap_chain3))) &&
            swap_chain3 != nullptr) {
            void** vtable3 = *reinterpret_cast<void***>(swap_chain3);
            // IDXGISwapChain3::ResizeBuffers1 = vtable slot 39
            out.resize_buffers1 = vtable3[39];
            swap_chain3->Release();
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

    if (addrs.resize_buffers1 != nullptr) {
        hook_runtime::CreateAndEnableHook(
            addrs.resize_buffers1,
            reinterpret_cast<void*>(&HookedResizeBuffers1),
            reinterpret_cast<void**>(&g_orig_resize_buffers1));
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
    if (swap_chain == nullptr) {
        return nullptr;
    }

    std::lock_guard<std::mutex> lock(g_track_mutex);
    auto it = g_tracked_swapchains.find(swap_chain);
    if (it == g_tracked_swapchains.end() || !it->second) {
        return nullptr;
    }

    if (it->second->dx12_queue != nullptr) {
        it->second->dx12_queue->AddRef();
        return it->second->dx12_queue;
    }

    if (it->second->dx12_device_key == 0 && device != nullptr) {
        it->second->dx12_device_key = reinterpret_cast<uintptr_t>(device);
    }
    return nullptr;
}

void Shutdown() {
    if (!g_initialized.exchange(false)) {
        return;
    }

    d3d11_rri::Shutdown();

    std::unordered_map<IDXGISwapChain*, std::shared_ptr<SwapChainTrackInfo>> to_release;
    {
        std::lock_guard<std::mutex> lock(g_track_mutex);
        to_release.swap(g_tracked_swapchains);
        g_intercepted_swapchains.clear();
        g_tracked_swapchain_count.store(0, std::memory_order_release);
    }
    to_release.clear();

    GlobalDx12QueueRegistry().Clear();
    g_dx12_registry_gen.fetch_add(1, std::memory_order_acq_rel);
    g_detected_api.store(static_cast<uint32_t>(ipc::GraphicsApi::Unknown), std::memory_order_release);
}

} // namespace cadence::dxgi_hook
