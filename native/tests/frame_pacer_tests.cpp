#include "consolemode/dx12_queue_registry.h"
#include "consolemode/frame_pacer.h"
#include "consolemode/ipc_protocol.h"
#include "consolemode/overlay_state.h"
#include "consolemode/present_arbiter.h"
#include "consolemode/swapchain_policy.h"
#include "consolemode/vrr_controller.h"

#include <array>
#include <cmath>
#include <cstdint>
#include <iostream>
#include <memory>
#include <string>
#include <vector>

namespace {

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

void TestRationalIntervals() {
    using consolemode::FramePacer;

    // 60 FPS = 16,666,667 ns
    Expect(FramePacer::ComputeTargetIntervalNs(60, 1) == 16'666'667LL, "60 FPS interval");
    // 40 FPS = 25,000,000 ns
    Expect(FramePacer::ComputeTargetIntervalNs(40, 1) == 25'000'000LL, "40 FPS interval");
    // 30 FPS = 33,333,333 ns
    Expect(FramePacer::ComputeTargetIntervalNs(30, 1) == 33'333'333LL, "30 FPS interval");
    // NTSC 39.96 FPS (3996/100) = 25,025,025 ns
    Expect(FramePacer::ComputeTargetIntervalNs(3996, 100) == 25'025'025LL, "39.96 NTSC interval");
    // NTSC 59.94 FPS (5994/100) = 16,683,350 ns
    Expect(FramePacer::ComputeTargetIntervalNs(5994, 100) == 16'683'350LL, "59.94 NTSC interval");
    // Uncapped
    Expect(FramePacer::ComputeTargetIntervalNs(0, 1) == 0, "Uncapped interval");
}

void TestHybridPacingAndTelemetry() {
    int64_t fake_now = 1'000'000'000LL;
    int64_t slept_total = 0;

    consolemode::FramePacer pacer(
        [&]() {
            // Advance slightly during spin-wait checks so the loop terminates deterministically.
            fake_now += 100'000LL;
            return fake_now;
        },
        [&](int64_t ns) {
            slept_total += ns;
            fake_now += ns;
        });

    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);

    // First frame sets anchor deadline
    pacer.Pace();
    // Simulate fast 5ms GPU frame, then pace 4 frames at 40 FPS (25ms)
    for (int i = 0; i < 4; ++i) {
        fake_now += 5'000'000LL;
        pacer.Pace();
    }

    const auto telemetry = pacer.Telemetry();
    Expect(slept_total > 0, "HybridWait invoked sleep");
    Expect(telemetry.frame_count == 5, "Frame count tracked");
    Expect(telemetry.avg_fps_x100 >= 3900 && telemetry.avg_fps_x100 <= 4100,
           "Average FPS near 40.00");
}

void TestHitchRecovery() {
    int64_t fake_now = 1'000'000'000LL;
    int64_t sleep_calls = 0;

    consolemode::FramePacer pacer(
        [&]() { return fake_now; },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    pacer.Configure(60, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.Pace(); // Anchor

    // Simulate a 200ms loading-screen hitch
    fake_now += 200'000'000LL;
    pacer.Pace();
    Expect(sleep_calls == 0, "No sleep during hitch");

    // Next frame after hitch (5ms render) should pace normally instead of bursting
    fake_now += 5'000'000LL;
    int64_t before = fake_now;
    // Allow spin loop to advance cleanly
    consolemode::FramePacer pacer2(
        [&]() {
            fake_now += 500'000LL;
            return fake_now;
        },
        [&](int64_t ns) { fake_now += ns; });
    pacer2.Configure(60, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer2.Pace();
    fake_now += 200'000'000LL;
    pacer2.Pace();
    before = fake_now;
    fake_now += 5'000'000LL;
    pacer2.Pace();
    Expect(fake_now - before >= 16'000'000LL, "Resumes normal 60 FPS pacing right after hitch");
}

void TestSwapChainPolicy() {
    using namespace consolemode::policy;

    // 1. DX11 windowed non-MSAA compatible format gets Flip Model + 2 buffers + Tearing + Waitable
    SwapChainUpgradeRequest req{};
    req.is_dx11 = true;
    req.windowed = true;
    req.sample_count = 1;
    req.buffer_count = 1;
    req.is_srgb_format = false;
    req.is_flip_compatible_format = true;
    req.current_swap_effect_is_flip = false;
    req.current_flags = 0;
    req.tearing_supported = true;
    req.want_flip_model = true;
    req.want_allow_tearing = true;
    req.want_waitable_object = true;

    auto dec = EvaluateSwapChainUpgrade(req);
    Expect(dec.should_upgrade, "DX11 eligible swapchain upgrades");
    Expect(dec.use_flip_discard, "Uses FLIP_DISCARD");
    Expect(dec.target_buffer_count == 2u, "Clamps buffer count 1 -> 2");
    Expect(dec.add_allow_tearing, "Enables allow tearing");
    Expect(dec.add_waitable_object, "Enables waitable object");
    Expect((dec.injected_flags_mask & kDxgiFlagAllowTearing) != 0u, "Injects ALLOW_TEARING mask");
    Expect((dec.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) != 0u, "Injects WAITABLE_OBJECT mask");

    // 2. MSAA rejected
    auto msaa_req = req;
    msaa_req.sample_count = 4;
    Expect(!EvaluateSwapChainUpgrade(msaa_req).should_upgrade, "Rejects MSAA swapchain");

    // 3. sRGB rejected
    auto srgb_req = req;
    srgb_req.is_srgb_format = true;
    Expect(!EvaluateSwapChainUpgrade(srgb_req).should_upgrade, "Rejects sRGB swapchain");

    // 4. DX12 skipped (already flip model)
    auto dx12_req = req;
    dx12_req.is_dx11 = false;
    Expect(!EvaluateSwapChainUpgrade(dx12_req).should_upgrade, "Skips non-DX11 swapchain");

    // 5. Existing flags aren't marked as newly injected
    auto existing_flags_req = req;
    existing_flags_req.current_swap_effect_is_flip = true;
    existing_flags_req.buffer_count = 3;
    existing_flags_req.current_flags = kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject;
    auto existing_dec = EvaluateSwapChainUpgrade(existing_flags_req);
    Expect(!existing_dec.should_upgrade, "No redundant upgrade when already configured");
    Expect(existing_dec.injected_flags_mask == 0u, "No newly injected flags when already present");

    // 6. ResizeBuffers preserves injected flags
    Expect(ComputeResizeBuffersFlags(0x2u, kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject) ==
               (0x2u | kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject),
           "ComputeResizeBuffersFlags preserves injected flags");

    // 7. Present tearing injection edge cases
    Expect(ShouldInjectPresentTearing(0, 0, true, false, true), "Injects tearing on windowed sync=0");
    Expect(!ShouldInjectPresentTearing(1, 0, true, false, true), "No tearing when sync=1");
    Expect(!ShouldInjectPresentTearing(0, 0, true, true, true), "No tearing in exclusive fullscreen");
    Expect(!ShouldInjectPresentTearing(0, kDxgiPresentTest, true, false, true), "No tearing on DXGI_PRESENT_TEST");
    Expect(!ShouldInjectPresentTearing(0, kDxgiPresentAllowTearing, true, false, true), "No redundant tearing flag");
    Expect(!ShouldInjectPresentTearing(0, 0, false, false, true), "No tearing if swapchain lacks flag");

    // 8. Disabling want_flip_model prevents silent Blt->Flip upgrade even if tearing/waitable requested
    auto no_flip_req = req;
    no_flip_req.current_swap_effect_is_flip = false;
    no_flip_req.want_flip_model = false;
    no_flip_req.want_allow_tearing = true;
    no_flip_req.want_waitable_object = true;
    Expect(!EvaluateSwapChainUpgrade(no_flip_req).should_upgrade,
           "Respects want_flip_model=false for legacy Blt swapchains");

    // 9. DX12 windowed tearing + waitable gating (never alters SwapEffect)
    SwapChainUpgradeRequest dx12{};
    dx12.is_dx12 = true;
    dx12.windowed = true;
    dx12.buffer_count = 3;
    dx12.current_swap_effect_is_flip = true;
    dx12.tearing_supported = true;
    dx12.want_allow_tearing = true;
    dx12.want_waitable_object = false;
    auto d12 = EvaluateSwapChainUpgrade(dx12);
    Expect(d12.should_upgrade && !d12.use_flip_discard, "DX12 upgrade preserves SwapEffect");
    Expect((d12.injected_flags_mask & kDxgiFlagAllowTearing) != 0u, "DX12 injects ALLOW_TEARING");
    Expect((d12.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) == 0u,
           "DX12 skips waitable when not requested");

    dx12.want_waitable_object = true;
    d12 = EvaluateSwapChainUpgrade(dx12);
    Expect((d12.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) != 0u,
           "DX12 injects waitable when requested");

    // 10. DX12 exclusive fullscreen does not inject windowed tearing or waitable flags
    dx12.windowed = false;
    Expect(!EvaluateSwapChainUpgrade(dx12).should_upgrade,
           "DX12 non-windowed skips windowed tearing/waitable injection");

    // 11. ComputeEffectiveSyncInterval (includes Review Focus #1)
    Expect(ComputeEffectiveSyncInterval(1, 0, true, true, true, false, 0) == 0u,
           "VRR tearing forces SyncInterval 0");
    Expect(ComputeEffectiveSyncInterval(1, 0, true, true, false, false, 0) == 1u,
           "Late-attached without ALLOW_TEARING keeps raw SyncInterval");
    Expect(ComputeEffectiveSyncInterval(1, 0, true, true, true, true, 0) == 1u,
           "Exclusive fullscreen VRR keeps raw SyncInterval");
    Expect(ComputeEffectiveSyncInterval(1, 3, false, false, false, false, 0) == 3u,
           "Fixed-Hz 40@120 forces SyncInterval 3");
    Expect(ComputeEffectiveSyncInterval(1, 4, false, false, false, false, 0) == 4u,
           "Fixed-Hz 30@120 forces SyncInterval 4");
    Expect(ComputeEffectiveSyncInterval(1, 2, false, false, false, false, kDxgiPresentTest) == 1u,
           "DXGI_PRESENT_TEST leaves SyncInterval untouched");
    Expect(ComputeEffectiveSyncInterval(1, 5, false, false, false, false, 0) == 1u,
           "Out-of-range target_sync_interval ignored");
}

void TestOverlayState() {
    using consolemode::OverlayState;
    using consolemode::ipc::OverlayHudMode;
    using consolemode::ipc::PacingMode;

    OverlayState state;

    // 1. Ring buffer wrap-around and ordering (push 250 values: 1..250, expect last 240: 11..250)
    for (int i = 1; i <= 250; ++i) {
        state.PushFrameTimeMs(static_cast<float>(i));
    }

    std::array<float, OverlayState::kHistoryCapacity> out{};
    const size_t count = state.CopyHistoryOrdered(out.data(), out.size());
    Expect(count == OverlayState::kHistoryCapacity, "Ring buffer filled to 240");
    Expect(std::abs(out[0] - 11.0f) < 0.01f, "Oldest sample is 11 after wrap");
    Expect(std::abs(out[239] - 250.0f) < 0.01f, "Newest sample is 250 after wrap");
    Expect(std::abs(state.AvgMs() - 130.5f) < 0.01f, "Average is 130.5ms");
    Expect(std::abs(state.MaxMs() - 250.0f) < 0.01f, "Max is 250ms");
    Expect(state.P99Ms() >= 247.0f && state.P99Ms() <= 249.0f, "P99 is 247-249ms");

    // 1b. P99 is distinct from a single worst outlier Max across 240 frames
    OverlayState p99_state;
    for (int i = 0; i < 239; ++i) {
        p99_state.PushFrameTimeMs(16.6f);
    }
    p99_state.PushFrameTimeMs(95.0f);
    Expect(p99_state.MaxMs() > 90.0f, "Max captures single 95ms spike");
    Expect(p99_state.P99Ms() < 20.0f, "P99 ignores single 1-in-240 outlier");

    // 2. Rising-edge toggle debounce
    Expect(!state.IsMenuOpen(), "Menu starts closed");
    Expect(state.UpdateToggleInputs(true, false), "Hotkey rising edge opens menu");
    Expect(state.IsMenuOpen(), "Menu is open");
    Expect(!state.UpdateToggleInputs(true, false), "Holding hotkey does not toggle again");
    Expect(state.IsMenuOpen(), "Menu stays open while held");
    Expect(!state.UpdateToggleInputs(false, false), "Release does not toggle");
    Expect(state.UpdateToggleInputs(false, true), "Controller chord rising edge closes menu");
    Expect(!state.IsMenuOpen(), "Menu closed after chord");

    // 3. Host sync and in-game overrides
    state.SyncFromHostConfig(1, 40, 1, PacingMode::HybridWait, true);
    Expect(state.IsOverlayEnabled(), "Overlay enabled from host config");
    Expect(state.TargetFpsNum() == 40u && state.CustomFps() == 40, "Host sync sets 40 FPS");

    const uint32_t seq0 = state.OverlayCommandSeq();
    state.ApplyPresetFps(60, 1);
    Expect(state.OverlayCommandSeq() == seq0 + 1, "Preset switch increments overlay_command_seq");
    Expect(state.TargetFpsNum() == 60u, "Target FPS updated to 60");

    state.AdjustCustomFps(-100);
    Expect(state.CustomFps() == 15 && state.TargetFpsNum() == 15u, "Custom FPS clamped at lower bound 15");
    state.AdjustCustomFps(500);
    Expect(state.CustomFps() == 360 && state.TargetFpsNum() == 360u, "Custom FPS clamped at upper bound 360");

    state.SetPacingMode(PacingMode::BusyWait);
    Expect(state.PacingMode() == PacingMode::BusyWait, "Pacing mode updated");
    Expect(state.OverlayCommandSeq() == seq0 + 4, "Each override increments command seq");

    // 4. HUD mode cycling
    Expect(state.HudMode() == OverlayHudMode::Mini, "Starts in Mini HUD");
    state.CycleHudMode();
    Expect(state.HudMode() == OverlayHudMode::Graph, "Cycles to Graph HUD");
    state.CycleHudMode();
    Expect(state.HudMode() == OverlayHudMode::Hidden, "Cycles to Hidden HUD");
    state.CycleHudMode();
    Expect(state.HudMode() == OverlayHudMode::Mini, "Cycles back to Mini HUD");
}

class MockVrrBackend final : public consolemode::vrr::IVrrBackend {
public:
    MockVrrBackend(consolemode::vrr::GpuVendor vendor, bool init_ok, bool supported, bool initial_enabled)
        : vendor_(vendor), init_ok_(init_ok), supported_(supported), enabled_(initial_enabled) {}

    consolemode::vrr::GpuVendor Vendor() const override { return vendor_; }
    bool Initialize() override {
        ++init_calls;
        return init_ok_;
    }
    void Shutdown() override { ++shutdown_calls; }
    bool IsSupported() const override { return supported_; }
    bool IsEnabled() const override { return enabled_; }
    bool SetEnabled(bool enabled) override {
        if (!supported_) return false;
        enabled_ = enabled;
        return true;
    }

    int init_calls = 0;
    int shutdown_calls = 0;

private:
    consolemode::vrr::GpuVendor vendor_;
    bool init_ok_;
    bool supported_;
    bool enabled_;
};

void TestVrrController() {
    using namespace consolemode::vrr;

    // 1. NVIDIA absent + AMD present with FreeSync -> selects AMD and toggles cleanly
    {
        std::vector<std::unique_ptr<IVrrBackend>> backends;
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Nvidia, false, false, false));
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Amd, true, true, false));
        VrrController ctrl(std::move(backends));

        Expect(ctrl.Initialize(), "Initializes when AMD backend succeeds");
        auto s = ctrl.QueryStatus();
        Expect(s.vendor == GpuVendor::Amd && s.driver_available && s.supported && !s.enabled, "Reports AMD FreeSync off");
        Expect(ctrl.SetEnabled(true), "Enables AMD FreeSync");
        Expect(ctrl.QueryStatus().enabled, "AMD FreeSync now enabled");
        Expect(ctrl.SetEnabled(false), "Disables AMD FreeSync");
        Expect(!ctrl.QueryStatus().enabled, "AMD FreeSync disabled again");
        ctrl.Shutdown();
        Expect(ctrl.QueryStatus().vendor == GpuVendor::None, "Reset to None on Shutdown");
    }

    // 2. NVIDIA present without VRR display + AMD present with VRR display -> prefers VRR-capable AMD
    {
        std::vector<std::unique_ptr<IVrrBackend>> backends;
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Nvidia, true, false, false));
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Amd, true, true, true));
        VrrController ctrl(std::move(backends));

        Expect(ctrl.Initialize(), "Initializes across dual-GPU system");
        auto s = ctrl.QueryStatus();
        Expect(s.vendor == GpuVendor::Amd && s.supported && s.enabled, "Selects first VRR-capable backend");
    }

    // 3. NVIDIA present without VRR display only -> reports Nvidia, supported=false, SetEnabled=false
    {
        std::vector<std::unique_ptr<IVrrBackend>> backends;
        auto* nv_raw = new MockVrrBackend(GpuVendor::Nvidia, true, false, false);
        backends.emplace_back(nv_raw);
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Amd, false, false, false));
        VrrController ctrl(std::move(backends));

        Expect(ctrl.Initialize(), "Initializes with driver fallback");
        auto s = ctrl.QueryStatus();
        Expect(s.vendor == GpuVendor::Nvidia && s.driver_available && !s.supported, "Reports Nvidia driver without VRR");
        Expect(!ctrl.SetEnabled(true), "Rejects SetEnabled when VRR unsupported");
        ctrl.Shutdown();
        Expect(nv_raw->shutdown_calls == 1, "Shutdown called once on initialized backend");
    }

    // 4. No GPU drivers present
    {
        std::vector<std::unique_ptr<IVrrBackend>> backends;
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Nvidia, false, false, false));
        backends.push_back(std::make_unique<MockVrrBackend>(GpuVendor::Amd, false, false, false));
        VrrController ctrl(std::move(backends));

        Expect(!ctrl.Initialize(), "Initialize returns false when no drivers present");
        auto s = ctrl.QueryStatus();
        Expect(s.vendor == GpuVendor::None && !s.driver_available && !s.supported, "Status reports None");
    }
}

void TestPresentArbiter() {
    using consolemode::arbiter::PresentArbiter;
    using consolemode::ipc::GraphicsApi;

    PresentArbiter arbiter(2000);

    // 1. Pure DX11 / DX12 allowed when depth == 0
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 1000, 0), "Pure DX11 allowed at depth 0");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX11, "ActiveApi records DX11");
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 1050, 0), "Pure DX12 allowed at depth 0");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX12, "ActiveApi records DX12");

    // 2. Nested present depth > 0 always suppressed across all APIs
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 1100, 1), "Nested DX11 depth 1 suppressed");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 1100, 1), "Nested Vulkan depth 1 suppressed");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 1100, 2), "Nested OpenGL depth 2 suppressed");

    // 3. Vulkan suppresses DXGI interop within 2000ms window and allows at >= 2000ms
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::Vulkan, 5000, 0), "Vulkan allowed");
    Expect(arbiter.ActiveApi() == GraphicsApi::Vulkan, "ActiveApi records Vulkan");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 5500, 0), "DXGI suppressed inside Vulkan 2000ms window");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 6999, 0), "DXGI still suppressed at 1999ms");
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX12, 7000, 0), "DXGI allowed once 2000ms window elapses");
    Expect(arbiter.ActiveApi() == GraphicsApi::DirectX12, "ActiveApi transitions back to DX12");

    // 4. OpenGL suppresses DXGI interop within 2000ms window and Reset clears active suppression
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::OpenGL, 10000, 0), "OpenGL allowed");
    Expect(arbiter.ActiveApi() == GraphicsApi::OpenGL, "ActiveApi records OpenGL");
    Expect(!arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 10500, 0), "DXGI suppressed inside OpenGL 2000ms window");
    arbiter.Reset();
    Expect(arbiter.ActiveApi() == GraphicsApi::Unknown, "Reset clears ActiveApi");
    Expect(arbiter.ShouldProcessPresent(GraphicsApi::DirectX11, 10500, 0), "DX11 allowed immediately after Reset");
}

void TestOverlayHudToggleAndInitialMode() {
    using namespace consolemode;

    OverlayState s;

    // 1. Host sets overlay enabled starting Hidden; user presses Alt+O -> restores Mini; hold doesn't flicker
    s.SyncFromHostConfig(1, 60, 1, ipc::PacingMode::HybridWait, true, ipc::OverlayHudMode::Hidden);
    Expect(s.IsOverlayEnabled(), "Overlay enabled on host sync");
    Expect(s.HudMode() == ipc::OverlayHudMode::Hidden, "Respects host Hidden start mode");

    Expect(s.UpdateHudToggleInput(true), "First Alt+O rising edge handled");
    Expect(s.HudMode() == ipc::OverlayHudMode::Mini, "Alt+O restores Mini when started Hidden");
    Expect(!s.UpdateHudToggleInput(true), "Holding Alt+O does not toggle repeatedly");
    Expect(!s.UpdateHudToggleInput(false), "Releasing Alt+O leaves state intact");

    // 2. Host updates FPS/pacing while initial HUD mode stays Hidden -> preserves user's in-game Alt+O Mini state
    s.SyncFromHostConfig(2, 40, 1, ipc::PacingMode::BusyWait, true, ipc::OverlayHudMode::Hidden);
    Expect(s.HudMode() == ipc::OverlayHudMode::Mini, "Host FPS update keeps in-game toggled HUD");

    // 3. Alt+O while menu is open closes menu AND hides HUD together
    s.SetMenuOpen(true);
    s.SetHudMode(ipc::OverlayHudMode::Graph);
    Expect(s.UpdateHudToggleInput(true), "Alt+O hides menu and Graph HUD");
    Expect(!s.IsMenuOpen() && s.HudMode() == ipc::OverlayHudMode::Hidden, "Menu closed and HUD Hidden");
    s.UpdateHudToggleInput(false);

    // 4. Alt+O again restores previous visible HUD mode (Graph)
    Expect(s.UpdateHudToggleInput(true), "Alt+O restores previous HUD mode");
    Expect(s.HudMode() == ipc::OverlayHudMode::Graph, "Restored Graph HUD mode");

    // 5. Explicit host HUD mode change applies immediately
    s.SyncFromHostConfig(3, 40, 1, ipc::PacingMode::BusyWait, true, ipc::OverlayHudMode::Mini);
    Expect(s.HudMode() == ipc::OverlayHudMode::Mini, "Changing initial HUD mode from host applies Mini");
}

void TestDx12QueueRegistry() {
    using consolemode::Dx12QueueRegistry;

    constexpr uintptr_t kDev1 = 0x1000u;
    constexpr uintptr_t kDev2 = 0x2000u;
    constexpr uintptr_t kSwapChainA = 0xA000u;
    constexpr uintptr_t kSwapChainB = 0xB000u;
    constexpr uintptr_t kSwapChainWrapped = 0xC000u;
    constexpr uintptr_t kPresentQueue = 0x1111u;
    constexpr uintptr_t kSecondaryQueue = 0x2222u;
    constexpr uintptr_t kBackgroundQueue = 0x3333u;

    Dx12QueueRegistry reg;

    // 1. Authoritative swapchain queue cannot be clobbered by other DIRECT queues in ExecuteCommandLists
    reg.RegisterAuthoritativeSwapChainQueue(kSwapChainA, kDev1, kPresentQueue);
    Expect(reg.HasAuthoritativeQueue(kSwapChainA, kDev1), "Authoritative queue recorded");
    reg.ObserveExecuteCommandLists(kDev1, kSecondaryQueue, 101u);
    reg.ObserveExecuteCommandLists(kDev1, kBackgroundQueue, 202u);
    Expect(reg.ResolveQueue(kSwapChainA, kDev1, 202u) == kPresentQueue,
           "Authoritative swapchain queue preserved despite multi-queue ExecuteCommandLists");

    // 2. Wrapped swapchain pointer falls back to authoritative device queue before ExecuteCommandLists fallback
    Expect(reg.ResolveQueue(kSwapChainWrapped, kDev1, 202u) == kPresentQueue,
           "Wrapped swapchain resolves to authoritative device queue");

    // 3. UnregisterSwapChain removes swapchain-specific entry
    reg.UnregisterSwapChain(kSwapChainA);
    Expect(!reg.HasAuthoritativeQueue(kSwapChainA, 0), "UnregisterSwapChain removes swapchain entry");

    // 4. Late-injection fallback (no authoritative registration): prefers Present thread queue over background thread queue
    reg.ObserveExecuteCommandLists(kDev2, kPresentQueue, 500u);
    reg.ObserveExecuteCommandLists(kDev2, kBackgroundQueue, 600u);
    Expect(!reg.HasAuthoritativeQueue(kSwapChainB, kDev2), "Fallback-only device is not marked authoritative");
    Expect(reg.ResolveQueue(kSwapChainB, kDev2, 500u) == kPresentQueue,
           "Late-injection prefers DIRECT queue submitting on Present thread");
    Expect(reg.ResolveQueue(kSwapChainB, kDev2, 999u) == kBackgroundQueue,
           "Unknown thread falls back to most recent device DIRECT queue on tie");

    // 4b. Higher submission frequency on main render queue prevents one-off secondary thread from displacing it
    reg.ObserveExecuteCommandLists(kDev2, kPresentQueue, 500u);
    reg.ObserveExecuteCommandLists(kDev2, kPresentQueue, 500u);
    reg.ObserveExecuteCommandLists(kDev2, kSecondaryQueue, 700u);
    Expect(reg.ResolveQueue(kSwapChainB, kDev2, 999u) == kPresentQueue,
           "Dominant DIRECT queue remains device fallback despite one-off secondary queue submission");

    // 4c. UnregisterCommandQueue purges destroyed queue from authoritative and fallback maps
    reg.UnregisterCommandQueue(kPresentQueue);
    Expect(reg.ResolveQueue(kSwapChainB, kDev2, 500u) != kPresentQueue,
           "UnregisterCommandQueue purges destroyed queue from thread/device fallbacks");
    Expect(reg.ResolveQueue(kSwapChainWrapped, kDev1, 202u) != kPresentQueue,
           "UnregisterCommandQueue purges destroyed queue from authoritative device map");

    // 5. Clear resets all entries
    reg.Clear();
    Expect(reg.ResolveQueue(kSwapChainWrapped, kDev1, 101u) == 0u, "Clear empties DX12 queue registry");
    Expect(reg.ResolveQueue(kSwapChainB, kDev2, 500u) == 0u, "Clear removes fallback entries");
}

void TestBusyWaitAndReset() {
    int64_t fake_now = 1'000'000'000LL;
    int sleep_calls = 0;

    consolemode::FramePacer pacer(
        [&]() {
            fake_now += 250'000LL;
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    pacer.Configure(60, 1, consolemode::ipc::PacingMode::BusyWait);
    pacer.Pace(); // Anchor
    fake_now += 2'000'000LL;
    pacer.Pace();

    Expect(sleep_calls == 0, "BusyWait never invokes sleep_fn");
    Expect(pacer.Telemetry().frame_count == 2, "BusyWait tracks frame count");

    pacer.Reset();
    const auto reset_telemetry = pacer.Telemetry();
    Expect(reset_telemetry.frame_count == 0, "Reset clears frame count");
    Expect(reset_telemetry.last_frametime_us == 0, "Reset clears last frametime");
    Expect(reset_telemetry.avg_fps_x100 == 0, "Reset clears avg fps");
    Expect(reset_telemetry.last_work_time_us == 0, "Reset clears last work time");
    Expect(reset_telemetry.avg_work_time_us == 0, "Reset clears avg work time");
    Expect(reset_telemetry.p99_frametime_us == 0, "Reset clears P99 frametime");
    Expect(reset_telemetry.one_percent_low_x100 == 0, "Reset clears 1% low FPS");
    Expect(reset_telemetry.hitch_count == 0, "Reset clears hitch count");
    Expect(reset_telemetry.budget_overrun_count == 0, "Reset clears budget overrun count");
    Expect(reset_telemetry.headroom_percent_x10 == 0, "Reset clears headroom");
    Expect(reset_telemetry.frametime_jitter_us == 0, "Reset clears jitter");
}

void TestStabilityTelemetryMetrics() {
    int64_t fake_now = 1'000'000'000LL;
    int calls_in_frame = 0;

    consolemode::FramePacer pacer(
        [&]() {
            if (calls_in_frame++ > 0) {
                fake_now += 500'000LL;
            }
            return fake_now;
        },
        [&](int64_t ns) { fake_now += ns; });

    auto step_frame = [&](int64_t work_ns) {
        fake_now += work_ns;
        calls_in_frame = 0;
        pacer.Pace();
    };

    // 1. Steady 10ms work under 40 FPS (25ms target) -> 60.0% headroom, near-0 jitter, 0 overruns, 0 hitches
    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);
    step_frame(0);
    for (int i = 0; i < 10; ++i) {
        step_frame(10'000'000LL);
    }

    auto t = pacer.Telemetry();
    Expect(t.last_work_time_us == 10'000u, "Tracks exact pre-sleep work time (10ms)");
    Expect(t.avg_work_time_us == 10'000u, "Tracks rolling average work time (10ms)");
    Expect(t.headroom_percent_x10 == 600u, "Computes 60.0% pacing headroom");
    Expect(t.budget_overrun_count == 0u, "Zero overruns when under budget");
    Expect(t.hitch_count == 0u, "Zero hitches on steady paced frames");
    Expect(t.frametime_jitter_us <= 100u, "Near-zero jitter on steady paced frames");
    Expect(t.p99_frametime_us == 25'000u, "P99 frametime equals 25ms target");
    Expect(t.one_percent_low_x100 == 4000u, "1% low equals 40.00 FPS on steady frames");

    // 2. Mild overrun (28ms > 25ms + 5%) increments budget_overrun_count without counting as a 1.5x hitch
    step_frame(28'000'000LL);
    t = pacer.Telemetry();
    Expect(t.budget_overrun_count == 1u, "28ms work triggers budget overrun");
    Expect(t.hitch_count == 0u, "28ms does not count as >1.5x hitch");

    // 3. Large 60ms hitch increments both overrun & hitch counters and depresses 1% low / P99
    step_frame(60'000'000LL);
    t = pacer.Telemetry();
    Expect(t.budget_overrun_count == 2u, "60ms hitch increments budget overrun");
    Expect(t.hitch_count == 1u, "60ms spike increments hitch count");
    Expect(t.p99_frametime_us == 60'000u, "P99 captures 60ms hitch");
    Expect(t.one_percent_low_x100 >= 1660u && t.one_percent_low_x100 <= 1675u, "1% low drops near 16.67 FPS");
    Expect(t.frametime_jitter_us > 1000u, "Jitter spikes after hitch");

    // 4. Uncapped mode reports 0 headroom and detects uncapped jitter + spike hitches
    pacer.Reset();
    pacer.Configure(0, 1, consolemode::ipc::PacingMode::HybridWait);
    step_frame(0);
    for (int i = 0; i < 10; ++i) {
        step_frame((i % 2 == 0) ? 10'000'000LL : 20'000'000LL);
    }
    t = pacer.Telemetry();
    Expect(t.headroom_percent_x10 == 0u, "Uncapped headroom is 0");
    Expect(t.frametime_jitter_us >= 4500u && t.frametime_jitter_us <= 5500u, "Uncapped alternating 10/20ms measures ~5ms MAD jitter");
    Expect(t.hitch_count == 0u, "Regular alternating work does not count as uncapped hitch");

    step_frame(40'000'000LL); // > 2x 15ms mean and >= 33.3ms
    t = pacer.Telemetry();
    Expect(t.hitch_count == 1u, "Uncapped 40ms spike (>2x mean and >=33.3ms) triggers hitch");
}

void TestOverlayStabilitySnapshot() {
    using namespace consolemode;

    OverlayState state;
    StabilityOverlaySnapshot raw{};
    raw.verdict = ipc::StabilityVerdictCode::BackgroundInterference;
    raw.stability_flags = ipc::StabilityFlagCpuAffinityOptimized | ipc::StabilityFlagProcessPriorityBoosted;
    raw.recommended_fps = 40;
    std::array<char, 32> unterminated{};
    unterminated.fill('X');
    for (size_t i = 0; i < 32; ++i) {
        raw.culprit[i] = unterminated[i];
    }

    state.UpdateStabilitySnapshot(raw);
    Expect(state.Stability().culprit[31] == '\0', "UpdateStabilitySnapshot guarantees null termination");
    Expect(state.Stability().verdict == ipc::StabilityVerdictCode::BackgroundInterference, "Preserves stability verdict");
    Expect(state.Stability().recommended_fps == 40u, "Preserves recommended FPS");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::Unknown)) == "Analyzing", "Unknown verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::Stable)) == "Stable", "Stable verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::GpuBound)) == "GPU Bound", "GpuBound verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::CpuBound)) == "CPU Bottleneck", "CpuBound verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::BackgroundInterference)) == "Background Hog", "BackgroundInterference verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::MemoryOrPagingHitch)) == "VRAM/RAM Hitch", "MemoryOrPagingHitch verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::PacingJitter)) == "Pacing Jitter", "PacingJitter verdict label");
    Expect(std::string(OverlayState::VerdictLabel(ipc::StabilityVerdictCode::ScanoutCadenceDrift)) == "Scanout Drift", "ScanoutCadenceDrift verdict label");
}

void TestIpcVrrExtensions() {
    static_assert(sizeof(consolemode::ipc::IpcBlock) == 256);
    static_assert(offsetof(consolemode::ipc::IpcBlock, target_sync_interval) == 184);
    static_assert(offsetof(consolemode::ipc::IpcBlock, scanout_judder_count) == 188);
    static_assert(offsetof(consolemode::ipc::IpcBlock, scanout_jitter_us) == 192);
    static_assert(offsetof(consolemode::ipc::IpcBlock, gpu_wait_time_us) == 196);
    static_assert(offsetof(consolemode::ipc::IpcBlock, active_sync_interval) == 200);
    static_assert(offsetof(consolemode::ipc::IpcBlock, overlay_chord_preset) == 204);
    static_assert(offsetof(consolemode::ipc::IpcBlock, overlay_keyboard_hotkey) == 208);
    static_assert(offsetof(consolemode::ipc::IpcBlock, reserved) == 212);
    Expect(consolemode::ipc::FlagGpuFencePacing == (1u << 3), "FlagGpuFencePacing bit 3");
    Expect(consolemode::ipc::FlagVrrMode == (1u << 4), "FlagVrrMode bit 4");
    Expect(consolemode::ipc::FlagFrameGenAware == (1u << 7), "FlagFrameGenAware bit 7");
    Expect(consolemode::ipc::FlagPlayStationGlyphs == (1u << 8), "FlagPlayStationGlyphs bit 8");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayChordPreset::Default) == 0u, "OverlayChordPreset::Default == 0");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayChordPreset::BumperBack) == 1u, "OverlayChordPreset::BumperBack == 1");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayChordPreset::BumperStart) == 2u, "OverlayChordPreset::BumperStart == 2");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayChordPreset::TriggerBack) == 3u, "OverlayChordPreset::TriggerBack == 3");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayChordPreset::GuideConfirm) == 4u, "OverlayChordPreset::GuideConfirm == 4");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayKeyboardHotkey::AltC) == 0u, "OverlayKeyboardHotkey::AltC == 0");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayKeyboardHotkey::AltEnd) == 1u, "OverlayKeyboardHotkey::AltEnd == 1");
    Expect(static_cast<uint32_t>(consolemode::ipc::OverlayKeyboardHotkey::AltF8) == 2u, "OverlayKeyboardHotkey::AltF8 == 2");
    Expect(static_cast<uint32_t>(consolemode::ipc::StabilityVerdictCode::ScanoutCadenceDrift) == 7u, "ScanoutCadenceDrift == 7");
}

void TestAdaptiveGpuSyncAndFgSkip() {
    // 1. Adaptive serial -> 1-frame pipelined switching (Review Focus #2)
    int64_t fake_now = 1'000'000'000LL;
    int64_t sleep_calls = 0;
    consolemode::FramePacer pacer(
        [&]() {
            fake_now += 100'000LL;
            return fake_now;
        },
        [&](int64_t ns) {
            ++sleep_calls;
            fake_now += ns;
        });

    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.Pace(0, false); // Anchor
    Expect(!pacer.UsePipelinedGpuSync(), "Starts in serial GPU sync mode");

    // 8 frames with 12 ms CPU + 18 ms GPU wait = 30 ms (> 105% of 25 ms = 26.25 ms)
    for (int i = 0; i < 8; ++i) {
        fake_now += 12'000'000LL + 18'000'000LL;
        pacer.Pace(18'000u, false);
    }
    Expect(pacer.UsePipelinedGpuSync(), "Switches to pipelined GPU sync after 8 serial-over-budget frames");
    Expect(pacer.Telemetry().gpu_wait_time_us == 18'000u, "Rolling GPU wait time tracks 18 ms");

    // 16 frames with 8 ms CPU + 10 ms GPU wait = 18 ms (< 90% of 25 ms = 22.5 ms)
    for (int i = 0; i < 16; ++i) {
        fake_now += 8'000'000LL + 10'000'000LL;
        pacer.Pace(10'000u, false);
    }
    Expect(!pacer.UsePipelinedGpuSync(), "Recovers to serial GPU sync after 16 clean frames");

    // 2. FG skip guard (< 35% of base target interval)
    int64_t fg_now = 2'000'000'000LL;
    int64_t fg_sleeps = 0;
    consolemode::FramePacer fg_pacer(
        [&]() {
            fg_now += 100'000LL;
            return fg_now;
        },
        [&](int64_t ns) {
            ++fg_sleeps;
            fg_now += ns;
        });
    fg_pacer.Configure(30, 1, consolemode::ipc::PacingMode::HybridWait);
    fg_pacer.SetFrameGenAware(true);
    fg_pacer.Pace(0, false); // Base frame at t=2.000s, next deadline = 2.033333s

    fg_now += 5'000'000LL; // +5 ms (< 35% of 33.33 ms = 11.67 ms)
    Expect(fg_pacer.ShouldSkipForFrameGen(fg_now), "FG skips interpolated frame arriving +5 ms later");
    fg_pacer.Pace(0, true);
    Expect(fg_sleeps == 0, "FG interpolated frame does not sleep");
    Expect(fg_pacer.Telemetry().frame_count == 2u, "FG interpolated frame still increments frame_count");

    fg_now += 28'333'333LL; // +33.33 ms after base frame, +28.33 ms after interpolated
    Expect(!fg_pacer.ShouldSkipForFrameGen(fg_now), "FG does not skip next base frame");
    fg_pacer.Pace(0, false);
    Expect(fg_pacer.Telemetry().frame_count == 3u, "Next base frame increments frame_count");
}

void TestScanoutTelemetry() {
    int64_t fake_now = 1'000'000'000LL;
    consolemode::FramePacer pacer(
        [&]() {
            fake_now += 100'000LL;
            return fake_now;
        },
        [&](int64_t ns) { fake_now += ns; });

    // 1. Fixed-Hz 40@120Hz (target_sync_interval = 3)
    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.SetTargetSyncInterval(3u);
    pacer.SetActiveSyncInterval(3u);
    pacer.RecordScanoutSample(1'000'000'000LL, 10u, true);
    pacer.RecordScanoutSample(1'000'000'000LL, 10u, true); // duplicate ignored
    pacer.RecordScanoutSample(1'025'000'000LL, 13u, true);
    pacer.RecordScanoutSample(1'050'000'000LL, 16u, true);
    Expect(pacer.Telemetry().scanout_judder_count == 0u, "Exact 3-refresh Fixed-Hz cadence has 0 judder");
    Expect(pacer.Telemetry().active_sync_interval == 3u, "Telemetry reports active_sync_interval = 3");

    pacer.RecordScanoutSample(1'066'666'667LL, 18u, true); // delta 2 != 3
    pacer.RecordScanoutSample(1'100'000'000LL, 22u, true); // delta 4 != 3
    Expect(pacer.Telemetry().scanout_judder_count == 2u, "Mismatched refresh deltas increment judder");

    // 2. VRR target_sync_interval = 0 at 30 FPS (33.33 ms) detects 20%+ drift
    pacer.Reset();
    pacer.Configure(30, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.SetTargetSyncInterval(0u);
    pacer.RecordScanoutSample(1'000'000'000LL, 0u, false);
    pacer.RecordScanoutSample(1'016'700'000LL, 0u, false); // 16.7 ms
    pacer.RecordScanoutSample(1'066'700'000LL, 0u, false); // 50.0 ms
    const auto vrr_t = pacer.Telemetry();
    Expect(vrr_t.scanout_judder_count >= 2u, "VRR 16.7/50ms swing increments judder");
    Expect(vrr_t.scanout_jitter_us > 10'000u, "VRR 16.7/50ms swing reports high scanout jitter");

    // 3. FG-aware output FPS > 1.5x base target suppresses scanout_judder_count
    pacer.Reset();
    pacer.Configure(30, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.SetFrameGenAware(true);
    pacer.SetTargetSyncInterval(0u);
    pacer.Pace(0, false);
    for (int i = 0; i < 6; ++i) {
        fake_now += 16'666'667LL; // 60 FPS output (> 1.5x 30 FPS)
        pacer.Pace(0, (i % 2) == 0);
    }
    pacer.RecordScanoutSample(2'000'000'000LL, 0u, false);
    pacer.RecordScanoutSample(2'016'666'667LL, 0u, false);
    pacer.RecordScanoutSample(2'033'333'334LL, 0u, false);
    Expect(pacer.Telemetry().scanout_judder_count == 0u, "FG output > 1.5x base suppresses scanout judder");

    // 4. Cross-domain transition between hardware SyncQPCTime and fallback QPC re-anchors without fake judder
    pacer.Reset();
    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.SetTargetSyncInterval(0u);
    pacer.RecordScanoutSample(1'000'000'000LL, 10u, true);  // hardware domain
    pacer.RecordScanoutSample(1'050'000'000LL, 0u, false);  // fallback domain (+50ms jump ignored via re-anchor)
    pacer.RecordScanoutSample(1'075'000'000LL, 0u, false);  // +25ms clean delta
    pacer.RecordScanoutSample(1'150'000'000LL, 20u, true);  // back to hardware domain (+75ms jump ignored)
    pacer.RecordScanoutSample(1'175'000'000LL, 21u, true);  // +25ms clean delta
    Expect(pacer.Telemetry().scanout_judder_count == 0u, "Cross-domain scanout transition does not produce fake judder");
    Expect(pacer.Telemetry().scanout_jitter_us == 0u, "Cross-domain scanout transition keeps jitter at 0");

    // 5. Rolling gpu_wait_time_us decays back to 0 when GPU waits stop
    pacer.Reset();
    pacer.Configure(40, 1, consolemode::ipc::PacingMode::HybridWait);
    pacer.Pace(0, false);
    fake_now += 20'000'000LL;
    pacer.Pace(15'000u, false);
    Expect(pacer.Telemetry().gpu_wait_time_us == 15'000u, "Initial GPU wait recorded");
    for (int i = 0; i < 32; ++i) {
        fake_now += 20'000'000LL;
        pacer.Pace(0u, false);
    }
    Expect(pacer.Telemetry().gpu_wait_time_us == 0u, "Rolling GPU wait decays back to 0 when waits cease");
}

void TestOverlayChordsAndGlyphLabels() {
    using namespace consolemode;
    constexpr uint16_t kGuide = 0x0400u;
    constexpr uint16_t kA = 0x1000u;
    constexpr uint16_t kLB = 0x0100u;
    constexpr uint16_t kRB = 0x0200u;
    constexpr uint16_t kBack = 0x0020u;
    constexpr uint16_t kStart = 0x0010u;

    // Default (0): accepts Guide+A OR LB+RB+Back
    Expect(MatchOverlayChord(0u, kGuide | kA, 0, 0), "Default accepts Guide+A");
    Expect(MatchOverlayChord(0u, kLB | kRB | kBack, 0, 0), "Default accepts LB+RB+Back");
    Expect(!MatchOverlayChord(0u, kLB | kRB | kStart, 0, 0), "Default rejects LB+RB+Start");

    // BumperBack (1): only LB+RB+Back
    Expect(MatchOverlayChord(1u, kLB | kRB | kBack, 0, 0), "BumperBack matches LB+RB+Back");
    Expect(!MatchOverlayChord(1u, kGuide | kA, 0, 0), "BumperBack rejects Guide+A");

    // BumperStart (2): only LB+RB+Start
    Expect(MatchOverlayChord(2u, kLB | kRB | kStart, 0, 0), "BumperStart matches LB+RB+Start");
    Expect(!MatchOverlayChord(2u, kLB | kRB | kBack, 0, 0), "BumperStart rejects LB+RB+Back");

    // TriggerBack (3): LT>=128 && RT>=128 && Back (Review Focus #5)
    Expect(!MatchOverlayChord(3u, kBack, 127, 128), "TriggerBack rejects LT=127");
    Expect(!MatchOverlayChord(3u, kBack, 128, 127), "TriggerBack rejects RT=127");
    Expect(!MatchOverlayChord(3u, 0, 255, 255), "TriggerBack rejects missing Back");
    Expect(MatchOverlayChord(3u, kBack, 128, 128), "TriggerBack matches LT=128 RT=128 Back");

    // GuideConfirm (4): only Guide+A
    Expect(MatchOverlayChord(4u, kGuide | kA, 0, 0), "GuideConfirm matches Guide+A");
    Expect(!MatchOverlayChord(4u, kLB | kRB | kBack, 0, 0), "GuideConfirm rejects LB+RB+Back");

    // Labels
    Expect(std::string(OverlayChordLabel(1u, false)) == "LB+RB+Back", "Xbox BumperBack label");
    Expect(std::string(OverlayChordLabel(1u, true)) == "L1+R1+Create", "PS BumperBack label");
    Expect(std::string(OverlayChordLabel(2u, false)) == "LB+RB+Start", "Xbox BumperStart label");
    Expect(std::string(OverlayChordLabel(2u, true)) == "L1+R1+Options", "PS BumperStart label");
    Expect(std::string(OverlayChordLabel(3u, false)) == "LT+RT+Back", "Xbox TriggerBack label");
    Expect(std::string(OverlayChordLabel(3u, true)) == "L2+R2+Create", "PS TriggerBack label");
    Expect(std::string(OverlayChordLabel(4u, false)) == "Guide+A", "Xbox GuideConfirm label");
    Expect(std::string(OverlayChordLabel(4u, true)) == "PS+Cross", "PS GuideConfirm label");
    Expect(std::string(OverlayChordLabel(0u, false)) == "LB+RB+Back", "Xbox Default concise label");
    Expect(std::string(OverlayChordLabel(0u, true)) == "L1+R1+Create", "PS Default concise label");
}

} // namespace

int main() {
    TestRationalIntervals();
    TestHybridPacingAndTelemetry();
    TestHitchRecovery();
    TestBusyWaitAndReset();
    TestStabilityTelemetryMetrics();
    TestOverlayStabilitySnapshot();
    TestIpcVrrExtensions();
    TestAdaptiveGpuSyncAndFgSkip();
    TestScanoutTelemetry();
    TestOverlayChordsAndGlyphLabels();
    TestSwapChainPolicy();
    TestOverlayState();
    TestVrrController();
    TestPresentArbiter();
    TestOverlayHudToggleAndInitialMode();
    TestDx12QueueRegistry();

    if (g_failures == 0) {
        std::cout << "All ConsoleModePro C++ native tests passed!\n";
        return 0;
    }
    return 1;
}
