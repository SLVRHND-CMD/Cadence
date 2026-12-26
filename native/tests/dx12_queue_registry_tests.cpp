#include "consolemode/dx12_queue_registry.h"

#include <atomic>
#include <cstdint>
#include <iostream>
#include <thread>
#include <vector>

namespace {

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

void TestZeroAndNullGuards() {
    using consolemode::Dx12QueueRegistry;

    Dx12QueueRegistry reg;
    reg.RegisterAuthoritativeSwapChainQueue(0, 0, 0);
    reg.RegisterAuthoritativeSwapChainQueue(0xA, 0, 0x1);
    reg.RegisterAuthoritativeSwapChainQueue(0xA, 0xD, 0);
    reg.ObserveExecuteCommandLists(0, 0x1, 1);
    reg.ObserveExecuteCommandLists(0xD, 0, 1);
    reg.UnregisterSwapChain(0);
    reg.UnregisterCommandQueue(0);

    Expect(!reg.HasAuthoritativeQueue(0xA, 0xD), "Zero device/queue registrations ignored");
    Expect(reg.ResolveQueue(0xA, 0xD, 1) == 0u, "Empty registry resolves to 0");
    Expect(reg.ResolveQueue(0, 0, 0) == 0u, "All-zero lookup resolves to 0");
}

void TestAuthoritativePriorityAndReplacement() {
    using consolemode::Dx12QueueRegistry;

    constexpr uintptr_t kDev1 = 0x1000u;
    constexpr uintptr_t kDev2 = 0x2000u;
    constexpr uintptr_t kScA = 0xA000u;
    constexpr uintptr_t kScB = 0xB000u;
    constexpr uintptr_t kScWrapped = 0xC000u;
    constexpr uintptr_t kQueue1 = 0x1111u;
    constexpr uintptr_t kQueue2 = 0x2222u;
    constexpr uintptr_t kQueue3 = 0x3333u;

    Dx12QueueRegistry reg;

    // 1. Authoritative swapchain queue overrides ExecuteCommandLists noise
    reg.RegisterAuthoritativeSwapChainQueue(kScA, kDev1, kQueue1);
    reg.ObserveExecuteCommandLists(kDev1, kQueue2, 10);
    reg.ObserveExecuteCommandLists(kDev1, kQueue2, 10);
    reg.ObserveExecuteCommandLists(kDev1, kQueue2, 10);
    Expect(reg.HasAuthoritativeQueue(kScA, kDev1), "Authoritative flag true for kScA/kDev1");
    Expect(reg.ResolveQueue(kScA, kDev1, 10) == kQueue1, "Authoritative swapchain queue preserved");

    // 2. Multiple swapchains on same device keep individual queues
    reg.RegisterAuthoritativeSwapChainQueue(kScB, kDev1, kQueue2);
    Expect(reg.ResolveQueue(kScA, kDev1, 10) == kQueue1, "kScA keeps kQueue1 after kScB registered");
    Expect(reg.ResolveQueue(kScB, kDev1, 10) == kQueue2, "kScB resolves to kQueue2");
    Expect(reg.ResolveQueue(kScWrapped, kDev1, 10) == kQueue2, "Device authoritative fallback updated to latest kQueue2");

    // 3. Swapchain queue replacement updates entry cleanly
    reg.RegisterAuthoritativeSwapChainQueue(kScA, kDev1, kQueue3);
    Expect(reg.ResolveQueue(kScA, kDev1, 10) == kQueue3, "kScA replaced with kQueue3");

    // 4. Multi-device isolation
    Expect(!reg.HasAuthoritativeQueue(0, kDev2), "kDev2 unaffected by kDev1 registrations");
    Expect(reg.ResolveQueue(0, kDev2, 10) == 0u, "kDev2 resolves to 0");

    // 5. UnregisterSwapChain removes only the targeted swapchain
    reg.UnregisterSwapChain(kScA);
    Expect(!reg.HasAuthoritativeQueue(kScA, 0), "kScA removed from authoritative swapchain map");
    Expect(reg.ResolveQueue(kScB, kDev1, 10) == kQueue2, "kScB intact after kScA unregistered");
    Expect(reg.HasAuthoritativeQueue(0, kDev1), "Device authoritative queue intact after UnregisterSwapChain");

    // 6. UnregisterCommandQueue purges authoritative swapchain and device entries
    reg.UnregisterCommandQueue(kQueue2);
    Expect(!reg.HasAuthoritativeQueue(kScB, 0), "UnregisterCommandQueue purges authoritative swapchain entry");
    Expect(reg.ResolveQueue(kScB, kDev1, 10) == kQueue3, "After purging kQueue2, kScB falls back to device authoritative kQueue3");
    reg.UnregisterCommandQueue(kQueue3);
    Expect(!reg.HasAuthoritativeQueue(kScB, kDev1), "UnregisterCommandQueue purges authoritative device queue");
    Expect(reg.ResolveQueue(kScB, kDev1, 10) == 0u, "Purged authoritative queues resolve to 0");
}

void TestLateInjectionFallbackAndCommandQueueTeardown() {
    using consolemode::Dx12QueueRegistry;

    constexpr uintptr_t kDev = 0x5000u;
    constexpr uintptr_t kSc = 0xF000u;
    constexpr uintptr_t kMain = 0x100u;
    constexpr uintptr_t kSecondary = 0x200u;
    constexpr uintptr_t kTertiary = 0x300u;

    Dx12QueueRegistry reg;

    // 1. Sequence tie-breaking picks most recently observed queue on equal count
    reg.ObserveExecuteCommandLists(kDev, kMain, 1);
    reg.ObserveExecuteCommandLists(kDev, kSecondary, 2);
    Expect(!reg.HasAuthoritativeQueue(kSc, kDev), "Fallback entries are not authoritative");
    Expect(reg.ResolveQueue(kSc, kDev, 1) == kMain, "Thread-specific fallback picks kMain for thread 1");
    Expect(reg.ResolveQueue(kSc, kDev, 2) == kSecondary, "Thread-specific fallback picks kSecondary for thread 2");
    Expect(reg.ResolveQueue(kSc, kDev, 99) == kSecondary, "Tie breaks toward most recently observed kSecondary");

    // 2. Dominant submission frequency beats recency
    reg.ObserveExecuteCommandLists(kDev, kMain, 1);
    reg.ObserveExecuteCommandLists(kDev, kMain, 1);
    reg.ObserveExecuteCommandLists(kDev, kTertiary, 3);
    Expect(reg.ResolveQueue(kSc, kDev, 99) == kMain, "Dominant queue kMain wins over recent kTertiary");

    // 3. Destroy dominant queue -> recalculates next best fallback (kSecondary vs kTertiary tie -> kTertiary newer)
    reg.UnregisterCommandQueue(kMain);
    Expect(reg.ResolveQueue(kSc, kDev, 1) == kTertiary, "After purging kMain, thread 1 falls back to newest remaining kTertiary");
    Expect(reg.ResolveQueue(kSc, kDev, 2) == kSecondary, "Thread 2 still resolves kSecondary");
    Expect(reg.ResolveQueue(kSc, kDev, 99) == kTertiary, "Device fallback recalculated to kTertiary");

    // 4. Purge remaining queues -> device entry cleanly removed
    reg.UnregisterCommandQueue(kSecondary);
    reg.UnregisterCommandQueue(kTertiary);
    Expect(reg.ResolveQueue(kSc, kDev, 99) == 0u, "All queues purged -> resolves to 0");

    // 5. Re-registration after teardown and Clear()
    reg.RegisterAuthoritativeSwapChainQueue(kSc, kDev, kMain);
    Expect(reg.ResolveQueue(kSc, kDev, 99) == kMain, "Re-registration succeeds after teardown");
    reg.Clear();
    Expect(reg.ResolveQueue(kSc, kDev, 99) == 0u, "Clear removes all entries");
}

void TestConcurrentAccess() {
    using consolemode::Dx12QueueRegistry;

    Dx12QueueRegistry reg;
    std::atomic<bool> start{false};

    auto writer = [&](uintptr_t dev, uintptr_t sc, uintptr_t q) {
        while (!start.load(std::memory_order_acquire)) {
        }
        for (uint32_t i = 0; i < 1000; ++i) {
            reg.RegisterAuthoritativeSwapChainQueue(sc, dev, q);
            reg.ObserveExecuteCommandLists(dev, q + 1, i % 4);
            (void)reg.ResolveQueue(sc, dev, i % 4);
            if (i % 50 == 0) {
                reg.UnregisterSwapChain(sc);
            }
            if (i % 100 == 0) {
                reg.UnregisterCommandQueue(q);
            }
        }
    };

    std::vector<std::thread> threads;
    for (int idx = 0; idx < 4; ++idx) {
        const uintptr_t base = static_cast<uintptr_t>(idx + 1) * 0x10000u;
        threads.emplace_back(writer, base, base + 0x100u, base + 0x10u);
    }

    start.store(true, std::memory_order_release);
    for (auto& t : threads) {
        t.join();
    }

    reg.Clear();
    Expect(reg.ResolveQueue(0x10100u, 0x10000u, 0) == 0u, "Clean state after concurrent operations and Clear");
}

} // namespace

int main() {
    TestZeroAndNullGuards();
    TestAuthoritativePriorityAndReplacement();
    TestLateInjectionFallbackAndCommandQueueTeardown();
    TestConcurrentAccess();

    if (g_failures == 0) {
        std::cout << "All dx12_queue_registry tests passed!\n";
        return 0;
    }
    return 1;
}
