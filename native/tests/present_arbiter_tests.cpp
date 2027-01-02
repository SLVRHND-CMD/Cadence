#include "cadence/present_arbiter.h"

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

void TestInitialAndDirectOwnership() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    PresentArbiter arbiter(2000);
    Expect(arbiter.ActiveApi() == GraphicsApi::Unknown, "Starts with Unknown active API");

    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 100, 0), "DX11 allowed");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi is DX11");

    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 200, 0), "DX12 allowed immediately after DX11");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX12, "ActiveApi is DX12");
}

void TestNestedDepthDoesNotMutateState() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    PresentArbiter arbiter(2000);
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 1000, 0), "Initial DX11 allowed");

    // Nested Vulkan call must be suppressed and must not start an interop suppression window or change ActiveApi.
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 1100, 1), "Nested Vulkan suppressed");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "Nested Vulkan leaves ActiveApi unchanged");
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 1200, 0), "Subsequent DX11 not suppressed by nested Vulkan");

    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 1300, 2), "Nested OpenGL depth 2 suppressed");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "Nested OpenGL leaves ActiveApi unchanged");
}

void TestInteropWindowBoundariesAndRefresh() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    PresentArbiter arbiter(2000);

    // Vulkan activates and suppresses DXGI for [t, t + 2000)
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 5000, 0), "Vulkan allowed at t=5000");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 5000, 0), "DX11 suppressed at window start");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 6999, 0), "DX12 suppressed at window - 1");

    // Refreshing Vulkan at t=6500 extends window to 8500
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 6500, 0), "Vulkan allowed at t=6500");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 7000, 0), "DX11 suppressed after window refresh");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 8499, 0), "DX12 suppressed at refreshed window - 1");

    // Direct Vulkan <-> OpenGL switching is always permitted
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 8000, 0), "OpenGL allowed during Vulkan window");
    Expect(arbiter.ActiveApi() == GraphicsApi::OpenGL, "ActiveApi switches to OpenGL");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 9999, 0), "DX11 suppressed at OpenGL window - 1");
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 10000, 0), "DX11 allowed at exact OpenGL window expiry");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi transitions back to DX11");
}

void TestZeroWindowAndNonMonotonicTimestampAndReset() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    // 0ms window disables interop suppression
    {
        PresentArbiter arbiter(0);
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 1000, 0), "Vulkan allowed with 0ms window");
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 1000, 0), "DX11 allowed immediately with 0ms window");
        Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi updates to DX11");
    }

    // Non-monotonic timestamp (now_ms < last_non_dxgi_ms) must not underflow and permanently lock out DXGI
    {
        PresentArbiter arbiter(2000);
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 5000, 0), "Vulkan allowed at t=5000");
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 4000, 0), "Earlier timestamp does not underflow-suppress DX11");
        Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi transitions to DX11");
    }

    // Reset clears both ActiveApi and suppression window
    {
        PresentArbiter arbiter(2000);
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 10000, 0), "OpenGL allowed");
        Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 10100, 0), "DX12 suppressed before Reset");
        arbiter.Reset();
        Expect(arbiter.ActiveApi() == GraphicsApi::Unknown, "Reset sets ActiveApi to Unknown");
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 10100, 0), "DX12 allowed immediately after Reset");
    }
}

void TestCanProcessPresentIsReadOnlyAndMatchesOwnership() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    // Initial state: returns true for all APIs without mutating ActiveApi().
    {
        PresentArbiter arbiter(2000);
        Expect(arbiter.CanProcessPresent(GraphicsApi::DirectX11, 100, 0), "CanProcess DX11 initially true");
        Expect(arbiter.CanProcessPresent(GraphicsApi::DirectX12, 100, 0), "CanProcess DX12 initially true");
        Expect(arbiter.CanProcessPresent(GraphicsApi::Vulkan, 100, 0), "CanProcess Vulkan initially true");
        Expect(arbiter.CanProcessPresent(GraphicsApi::OpenGL, 100, 0), "CanProcess OpenGL initially true");
        Expect(arbiter.ActiveApi() == GraphicsApi::Unknown, "CanProcessPresent leaves ActiveApi Unknown");

        // Nested depth > 0 returns false for all APIs.
        Expect(!arbiter.CanProcessPresent(GraphicsApi::DirectX11, 100, 1), "CanProcess nested DX11 false");
        Expect(!arbiter.CanProcessPresent(GraphicsApi::DirectX12, 100, 1), "CanProcess nested DX12 false");
        Expect(!arbiter.CanProcessPresent(GraphicsApi::Vulkan, 100, 1), "CanProcess nested Vulkan false");
        Expect(!arbiter.CanProcessPresent(GraphicsApi::OpenGL, 100, 2), "CanProcess nested OpenGL false");
        Expect(arbiter.ActiveApi() == GraphicsApi::Unknown, "Nested CanProcessPresent leaves ActiveApi Unknown");
    }

    // Interop window: non-mutating check must not refresh last_non_dxgi_ms_ or change ActiveApi().
    {
        PresentArbiter arbiter(2000);
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 5000, 0), "Vulkan claims ownership at t=5000");
        Expect(!arbiter.CanProcessPresent(GraphicsApi::DirectX11, 5000, 0), "CanProcess DX11 false at window start");
        Expect(!arbiter.CanProcessPresent(GraphicsApi::DirectX12, 6999, 0), "CanProcess DX12 false at window - 1");

        // Querying OpenGL/Vulkan via CanProcessPresent must NOT extend window past 7000 or change ActiveApi.
        Expect(arbiter.CanProcessPresent(GraphicsApi::OpenGL, 6500, 0), "CanProcess OpenGL true during Vulkan window");
        Expect(arbiter.CanProcessPresent(GraphicsApi::Vulkan, 6900, 0), "CanProcess Vulkan true during Vulkan window");
        Expect(arbiter.ActiveApi() == GraphicsApi::Vulkan, "CanProcessPresent does not switch ActiveApi from Vulkan");

        // Exact expiry at 7000 (not extended to 8500 or 8900).
        Expect(arbiter.CanProcessPresent(GraphicsApi::DirectX11, 7000, 0), "CanProcess DX11 true at exact window expiry");
        Expect(arbiter.ActiveApi() == GraphicsApi::Vulkan, "CanProcessPresent expiry check does not commit ActiveApi");
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 7000, 0), "ShouldProcess DX11 commits at expiry");
        Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi transitions to DX11 after ShouldProcessPresent");
    }

    // Zero window and non-monotonic timestamp match ShouldProcessPresent.
    {
        PresentArbiter zero_arbiter(0);
        Expect(zero_arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 1000, 0), "Vulkan allowed with 0ms window");
        Expect(zero_arbiter.CanProcessPresent(GraphicsApi::DirectX11, 1000, 0), "CanProcess DX11 true with 0ms window");
        Expect(zero_arbiter.ActiveApi() == GraphicsApi::Vulkan, "CanProcessPresent leaves ActiveApi Vulkan (0ms window)");

        PresentArbiter arbiter(2000);
        Expect(arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 5000, 0), "OpenGL allowed at t=5000");
        Expect(arbiter.CanProcessPresent(GraphicsApi::DirectX12, 4000, 0), "CanProcess DX12 true on earlier timestamp");
        Expect(arbiter.ActiveApi() == GraphicsApi::OpenGL, "CanProcessPresent leaves ActiveApi OpenGL on earlier timestamp");
    }
}

void TestConcurrentSafety() {
    using cadence::arbiter::PresentArbiter;
    using cadence::ipc::GraphicsApi;

    PresentArbiter arbiter(100);
    std::atomic<bool> start{false};
    std::atomic<int> processed{0};

    auto worker = [&](GraphicsApi api, uint64_t base_ms) {
        while (!start.load(std::memory_order_acquire)) {
        }
        for (uint64_t i = 0; i < 2000; ++i) {
            const int depth = (i % 5 == 0) ? 1 : 0;
            (void)arbiter.CanProcessPresent(api, base_ms + i, depth);
            if (arbiter.ShouldProcessPresent(api, base_ms + i, depth)) {
                processed.fetch_add(1, std::memory_order_relaxed);
            }
            (void)arbiter.ActiveApi();
            if (i % 250 == 0 && api == GraphicsApi::DirectX11) {
                arbiter.Reset();
            }
        }
    };

    std::vector<std::thread> threads;
    threads.emplace_back(worker, GraphicsApi::DirectX11, 1000);
    threads.emplace_back(worker, GraphicsApi::DirectX12, 1000);
    threads.emplace_back(worker, GraphicsApi::Vulkan, 1000);
    threads.emplace_back(worker, GraphicsApi::OpenGL, 1000);

    start.store(true, std::memory_order_release);
    for (auto& t : threads) {
        t.join();
    }

    Expect(processed.load() > 0, "Concurrent calls processed cleanly");
}

} // namespace

int main() {
    TestInitialAndDirectOwnership();
    TestNestedDepthDoesNotMutateState();
    TestInteropWindowBoundariesAndRefresh();
    TestZeroWindowAndNonMonotonicTimestampAndReset();
    TestCanProcessPresentIsReadOnlyAndMatchesOwnership();
    TestConcurrentSafety();

    if (g_failures == 0) {
        std::cout << "All present_arbiter tests passed!\n";
        return 0;
    }
    return 1;
}
