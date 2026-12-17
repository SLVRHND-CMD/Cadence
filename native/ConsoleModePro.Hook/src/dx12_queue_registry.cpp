#include "consolemode/dx12_queue_registry.h"

namespace consolemode {

void Dx12QueueRegistry::RegisterAuthoritativeSwapChainQueue(
    uintptr_t swap_chain,
    uintptr_t device,
    uintptr_t queue) {
    if (device == 0 || queue == 0) {
        return;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    if (swap_chain != 0) {
        swapchain_queues_[swap_chain] = queue;
    }
    authoritative_device_queues_[device] = queue;
}

void Dx12QueueRegistry::ObserveExecuteCommandLists(
    uintptr_t device,
    uintptr_t queue,
    uint32_t thread_id) {
    if (device == 0 || queue == 0) {
        return;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    thread_fallback_queues_[DeviceThreadKey{ device, thread_id }] = queue;

    auto& stats_map = device_queue_stats_[device];
    auto& entry = stats_map[queue];
    ++entry.count;
    entry.last_seen_seq = ++observe_seq_;

    // Pick the queue with the highest submission count (tie-breaking by most recently observed)
    // so a one-off secondary DIRECT queue cannot permanently displace the main render queue.
    uintptr_t best_queue = queue;
    uint64_t best_count = entry.count;
    uint64_t best_seq = entry.last_seen_seq;
    for (const auto& [candidate_q, st] : stats_map) {
        if (st.count > best_count || (st.count == best_count && st.last_seen_seq > best_seq)) {
            best_queue = candidate_q;
            best_count = st.count;
            best_seq = st.last_seen_seq;
        }
    }
    device_fallback_queues_[device] = best_queue;
}

uintptr_t Dx12QueueRegistry::ResolveQueue(
    uintptr_t swap_chain,
    uintptr_t device,
    uint32_t present_thread_id) const {
    std::lock_guard<std::mutex> lock(mutex_);

    if (swap_chain != 0) {
        auto sc_it = swapchain_queues_.find(swap_chain);
        if (sc_it != swapchain_queues_.end()) {
            return sc_it->second;
        }
    }

    if (device != 0) {
        auto auth_dev_it = authoritative_device_queues_.find(device);
        if (auth_dev_it != authoritative_device_queues_.end()) {
            return auth_dev_it->second;
        }

        auto thread_it = thread_fallback_queues_.find(DeviceThreadKey{ device, present_thread_id });
        if (thread_it != thread_fallback_queues_.end()) {
            return thread_it->second;
        }

        auto dev_it = device_fallback_queues_.find(device);
        if (dev_it != device_fallback_queues_.end()) {
            return dev_it->second;
        }
    }

    return 0;
}

bool Dx12QueueRegistry::HasAuthoritativeQueue(uintptr_t swap_chain, uintptr_t device) const {
    std::lock_guard<std::mutex> lock(mutex_);

    if (swap_chain != 0 && swapchain_queues_.find(swap_chain) != swapchain_queues_.end()) {
        return true;
    }
    if (device != 0 && authoritative_device_queues_.find(device) != authoritative_device_queues_.end()) {
        return true;
    }
    return false;
}

void Dx12QueueRegistry::UnregisterSwapChain(uintptr_t swap_chain) {
    if (swap_chain == 0) {
        return;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    swapchain_queues_.erase(swap_chain);
}

void Dx12QueueRegistry::UnregisterCommandQueue(uintptr_t queue) {
    if (queue == 0) {
        return;
    }

    std::lock_guard<std::mutex> lock(mutex_);

    for (auto it = swapchain_queues_.begin(); it != swapchain_queues_.end();) {
        if (it->second == queue) {
            it = swapchain_queues_.erase(it);
        } else {
            ++it;
        }
    }

    for (auto it = authoritative_device_queues_.begin(); it != authoritative_device_queues_.end();) {
        if (it->second == queue) {
            it = authoritative_device_queues_.erase(it);
        } else {
            ++it;
        }
    }

    for (auto it = thread_fallback_queues_.begin(); it != thread_fallback_queues_.end();) {
        if (it->second == queue) {
            it = thread_fallback_queues_.erase(it);
        } else {
            ++it;
        }
    }

    for (auto dev_it = device_queue_stats_.begin(); dev_it != device_queue_stats_.end();) {
        dev_it->second.erase(queue);
        if (dev_it->second.empty()) {
            device_fallback_queues_.erase(dev_it->first);
            dev_it = device_queue_stats_.erase(dev_it);
        } else {
            uintptr_t best_queue = 0;
            uint64_t best_count = 0;
            uint64_t best_seq = 0;
            for (const auto& [candidate_q, st] : dev_it->second) {
                if (best_queue == 0 || st.count > best_count ||
                    (st.count == best_count && st.last_seen_seq > best_seq)) {
                    best_queue = candidate_q;
                    best_count = st.count;
                    best_seq = st.last_seen_seq;
                }
            }
            device_fallback_queues_[dev_it->first] = best_queue;
            ++dev_it;
        }
    }
}

void Dx12QueueRegistry::Clear() {
    std::lock_guard<std::mutex> lock(mutex_);
    observe_seq_ = 0;
    swapchain_queues_.clear();
    authoritative_device_queues_.clear();
    thread_fallback_queues_.clear();
    device_fallback_queues_.clear();
    device_queue_stats_.clear();
}

Dx12QueueRegistry& GlobalDx12QueueRegistry() {
    static Dx12QueueRegistry instance;
    return instance;
}

} // namespace consolemode
