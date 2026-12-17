#pragma once

#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <utility>

namespace consolemode {

/// <summary>
/// Thread-safe registry mapping DX12 swapchains and devices to their authoritative
/// presentation command queue without allowing unrelated ExecuteCommandLists calls
/// to overwrite a known swapchain queue.
/// </summary>
class Dx12QueueRegistry {
public:
    void RegisterAuthoritativeSwapChainQueue(uintptr_t swap_chain, uintptr_t device, uintptr_t queue);
    void ObserveExecuteCommandLists(uintptr_t device, uintptr_t queue, uint32_t thread_id);

    uintptr_t ResolveQueue(uintptr_t swap_chain, uintptr_t device, uint32_t present_thread_id) const;
    bool HasAuthoritativeQueue(uintptr_t swap_chain, uintptr_t device) const;

    void UnregisterSwapChain(uintptr_t swap_chain);
    void UnregisterCommandQueue(uintptr_t queue);
    void Clear();

private:
    struct DeviceThreadKey {
        uintptr_t device = 0;
        uint32_t thread_id = 0;

        bool operator==(const DeviceThreadKey& other) const noexcept {
            return device == other.device && thread_id == other.thread_id;
        }
    };

    struct DeviceThreadKeyHash {
        size_t operator()(const DeviceThreadKey& key) const noexcept {
            const size_t h1 = std::hash<uintptr_t>{}(key.device);
            const size_t h2 = std::hash<uint32_t>{}(key.thread_id);
            return h1 ^ (h2 + 0x9e3779b97f4a7c15ULL + (h1 << 6) + (h1 >> 2));
        }
    };

    struct DeviceFallbackStats {
        uint64_t count = 0;
        uint64_t last_seen_seq = 0;
    };

    mutable std::mutex mutex_;
    uint64_t observe_seq_ = 0;
    std::unordered_map<uintptr_t, uintptr_t> swapchain_queues_;
    std::unordered_map<uintptr_t, uintptr_t> authoritative_device_queues_;
    std::unordered_map<DeviceThreadKey, uintptr_t, DeviceThreadKeyHash> thread_fallback_queues_;
    std::unordered_map<uintptr_t, uintptr_t> device_fallback_queues_;
    std::unordered_map<uintptr_t, std::unordered_map<uintptr_t, DeviceFallbackStats>> device_queue_stats_;
};

Dx12QueueRegistry& GlobalDx12QueueRegistry();

} // namespace consolemode
