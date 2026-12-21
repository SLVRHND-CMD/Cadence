#include "consolemode/swapchain_policy.h"

#include <cstdint>
#include <iostream>

namespace {

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

consolemode::policy::SwapChainUpgradeRequest BaseDx11Request() {
    consolemode::policy::SwapChainUpgradeRequest req{};
    req.is_dx11 = true;
    req.is_dx12 = false;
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
    return req;
}

void TestDx11UpgradeMatrix() {
    using namespace consolemode::policy;

    // 1. Eligible legacy Blt DX11 windowed swapchain upgrades fully
    {
        auto req = BaseDx11Request();
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(dec.should_upgrade, "DX11 eligible Blt upgrades");
        Expect(dec.use_flip_discard, "DX11 Blt uses FLIP_DISCARD");
        Expect(dec.target_buffer_count == 2u, "DX11 clamps buffer_count 1 -> 2");
        Expect(dec.add_allow_tearing, "DX11 enables ALLOW_TEARING");
        Expect(dec.add_waitable_object, "DX11 enables WAITABLE_OBJECT");
        Expect(dec.injected_flags_mask == (kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject),
               "DX11 injects both tearing and waitable flags");
    }

    // 2. Buffer count 0 clamps to 2; buffer count 3 is preserved
    {
        auto req0 = BaseDx11Request();
        req0.buffer_count = 0;
        Expect(EvaluateSwapChainUpgrade(req0).target_buffer_count == 2u, "DX11 clamps buffer_count 0 -> 2");

        auto req3 = BaseDx11Request();
        req3.buffer_count = 3;
        Expect(EvaluateSwapChainUpgrade(req3).target_buffer_count == 3u, "DX11 preserves buffer_count 3");
    }

    // 3. Exclusive fullscreen, neither API, MSAA, sRGB, incompatible format rejected
    {
        auto fs = BaseDx11Request();
        fs.windowed = false;
        Expect(!EvaluateSwapChainUpgrade(fs).should_upgrade, "DX11 fullscreen rejected");

        auto none = BaseDx11Request();
        none.is_dx11 = false;
        none.is_dx12 = false;
        Expect(!EvaluateSwapChainUpgrade(none).should_upgrade, "Neither DX11 nor DX12 rejected");

        auto msaa = BaseDx11Request();
        msaa.sample_count = 4;
        Expect(!EvaluateSwapChainUpgrade(msaa).should_upgrade, "DX11 MSAA rejected");

        auto srgb = BaseDx11Request();
        srgb.is_srgb_format = true;
        Expect(!EvaluateSwapChainUpgrade(srgb).should_upgrade, "DX11 sRGB rejected");

        auto incompat = BaseDx11Request();
        incompat.is_flip_compatible_format = false;
        Expect(!EvaluateSwapChainUpgrade(incompat).should_upgrade, "DX11 incompatible format rejected");
    }

    // 4. All want flags false -> no-op
    {
        auto req = BaseDx11Request();
        req.want_flip_model = false;
        req.want_allow_tearing = false;
        req.want_waitable_object = false;
        Expect(!EvaluateSwapChainUpgrade(req).should_upgrade, "DX11 no requested features -> no-op");
    }

    // 5. want_flip_model=false blocks Blt->Flip upgrade, but allows flag injection on already-Flip DX11
    {
        auto blt = BaseDx11Request();
        blt.want_flip_model = false;
        blt.current_swap_effect_is_flip = false;
        Expect(!EvaluateSwapChainUpgrade(blt).should_upgrade, "DX11 Blt blocks silent upgrade when want_flip_model=false");

        auto flip = BaseDx11Request();
        flip.want_flip_model = false;
        flip.current_swap_effect_is_flip = true;
        flip.buffer_count = 2;
        auto dec = EvaluateSwapChainUpgrade(flip);
        Expect(dec.should_upgrade && !dec.use_flip_discard, "DX11 already-Flip allows flag injection without changing SwapEffect");
        Expect(dec.injected_flags_mask == (kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject),
               "DX11 already-Flip injects requested flags");
    }

    // 6. tearing_supported=false skips ALLOW_TEARING while still allowing waitable/flip
    {
        auto req = BaseDx11Request();
        req.tearing_supported = false;
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(dec.should_upgrade, "DX11 upgrades even without tearing support");
        Expect(!dec.add_allow_tearing, "DX11 does not add tearing when unsupported");
        Expect((dec.injected_flags_mask & kDxgiFlagAllowTearing) == 0u, "DX11 does not inject tearing mask when unsupported");
        Expect(dec.add_waitable_object && (dec.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) != 0u,
               "DX11 still injects waitable object");
    }

    // 7. Existing flags are not marked as newly injected
    {
        auto req = BaseDx11Request();
        req.current_swap_effect_is_flip = true;
        req.buffer_count = 3;
        req.current_flags = kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject;
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(!dec.should_upgrade, "DX11 already-configured swapchain does not upgrade");
        Expect(dec.injected_flags_mask == 0u, "DX11 does not double-inject existing flags");
    }

    // 8. Buffer count clamp alone triggers upgrade on already-Flip DX11
    {
        auto req = BaseDx11Request();
        req.current_swap_effect_is_flip = true;
        req.buffer_count = 1;
        req.current_flags = kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject;
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(dec.should_upgrade && dec.target_buffer_count == 2u, "DX11 buffer count clamp triggers upgrade");
        Expect(dec.injected_flags_mask == 0u, "DX11 buffer count clamp does not inject flags");
    }
}

void TestDx12UpgradeMatrix() {
    using namespace consolemode::policy;

    SwapChainUpgradeRequest base{};
    base.is_dx12 = true;
    base.windowed = true;
    base.buffer_count = 3;
    base.current_swap_effect_is_flip = true;
    base.tearing_supported = true;
    base.want_allow_tearing = true;
    base.want_waitable_object = false;

    // 1. DX12 windowed tearing never sets use_flip_discard
    {
        auto dec = EvaluateSwapChainUpgrade(base);
        Expect(dec.should_upgrade && !dec.use_flip_discard, "DX12 preserves SwapEffect");
        Expect(dec.add_allow_tearing && (dec.injected_flags_mask & kDxgiFlagAllowTearing) != 0u, "DX12 injects tearing");
        Expect(!dec.add_waitable_object && (dec.injected_flags_mask & kDxgiFlagFrameLatencyWaitableObject) == 0u,
               "DX12 respects want_waitable_object=false");
    }

    // 2. DX12 waitable + buffer clamp
    {
        auto req = base;
        req.buffer_count = 1;
        req.want_waitable_object = true;
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(dec.should_upgrade && dec.target_buffer_count == 2u, "DX12 clamps buffer count 1 -> 2");
        Expect(dec.injected_flags_mask == (kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject),
               "DX12 injects tearing and waitable");
    }

    // 3. DX12 no requested flags -> no-op
    {
        auto req = base;
        req.want_allow_tearing = false;
        req.want_waitable_object = false;
        Expect(!EvaluateSwapChainUpgrade(req).should_upgrade, "DX12 no requested flags -> no-op");
    }

    // 4. DX12 fullscreen rejected
    {
        auto req = base;
        req.windowed = false;
        Expect(!EvaluateSwapChainUpgrade(req).should_upgrade, "DX12 fullscreen rejected");
    }

    // 5. DX12 tearing unsupported with only tearing requested -> no-op
    {
        auto req = base;
        req.tearing_supported = false;
        Expect(!EvaluateSwapChainUpgrade(req).should_upgrade, "DX12 tearing unsupported -> no-op");
    }

    // 6. DX12 already has flags -> no-op
    {
        auto req = base;
        req.want_waitable_object = true;
        req.current_flags = kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject;
        auto dec = EvaluateSwapChainUpgrade(req);
        Expect(!dec.should_upgrade && dec.injected_flags_mask == 0u, "DX12 existing flags -> no-op");
    }
}

void TestResizeBuffersAndSyncInterval() {
    using namespace consolemode::policy;

    // ResizeBuffers preserves both game flags and injected flags
    Expect(ComputeResizeBuffersFlags(0x0u, 0x0u) == 0x0u, "ResizeBuffers zero flags");
    Expect(ComputeResizeBuffersFlags(0x2u, kDxgiFlagAllowTearing) == (0x2u | kDxgiFlagAllowTearing),
           "ResizeBuffers merges tearing flag");
    Expect(ComputeResizeBuffersFlags(0x2u | kDxgiFlagAllowTearing, kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject) ==
               (0x2u | kDxgiFlagAllowTearing | kDxgiFlagFrameLatencyWaitableObject),
           "ResizeBuffers idempotent merge");

    // VRR windowed with tearing forces SyncInterval 0
    Expect(ComputeEffectiveSyncInterval(1, 3, true, true, true, false, 0) == 0u,
           "VRR windowed tearing forces SyncInterval 0");
    // VRR missing any precondition preserves raw sync interval
    Expect(ComputeEffectiveSyncInterval(1, 3, true, false, true, false, 0) == 1u,
           "VRR without want_allow_tearing keeps raw SyncInterval");
    Expect(ComputeEffectiveSyncInterval(1, 3, true, true, false, false, 0) == 1u,
           "VRR without has_allow_tearing keeps raw SyncInterval");
    Expect(ComputeEffectiveSyncInterval(1, 3, true, true, true, true, 0) == 1u,
           "VRR fullscreen keeps raw SyncInterval");

    // Fixed-Hz accepts 1..4 only
    Expect(ComputeEffectiveSyncInterval(1, 0, false, false, false, false, 0) == 1u, "Fixed-Hz target 0 keeps raw");
    Expect(ComputeEffectiveSyncInterval(0, 1, false, false, false, false, 0) == 1u, "Fixed-Hz target 1 applied");
    Expect(ComputeEffectiveSyncInterval(0, 2, false, false, false, false, 0) == 2u, "Fixed-Hz target 2 applied");
    Expect(ComputeEffectiveSyncInterval(0, 3, false, false, false, false, 0) == 3u, "Fixed-Hz target 3 applied");
    Expect(ComputeEffectiveSyncInterval(0, 4, false, false, false, false, 0) == 4u, "Fixed-Hz target 4 applied");
    Expect(ComputeEffectiveSyncInterval(1, 5, false, false, false, false, 0) == 1u, "Fixed-Hz target 5 ignored");
    Expect(ComputeEffectiveSyncInterval(2, 99, false, false, false, false, 0) == 2u, "Fixed-Hz target 99 ignored");

    // DXGI_PRESENT_TEST always leaves SyncInterval untouched
    Expect(ComputeEffectiveSyncInterval(2, 0, true, true, true, false, kDxgiPresentTest) == 2u,
           "DXGI_PRESENT_TEST bypasses VRR SyncInterval override");
    Expect(ComputeEffectiveSyncInterval(1, 3, false, false, false, false, kDxgiPresentTest) == 1u,
           "DXGI_PRESENT_TEST bypasses Fixed-Hz SyncInterval override");
}

void TestShouldInjectPresentTearingMatrix() {
    using namespace consolemode::policy;

    Expect(ShouldInjectPresentTearing(0, 0, true, false, true), "Injects tearing when all conditions met");
    Expect(ShouldInjectPresentTearing(0, 0x4u, true, false, true), "Injects tearing alongside unrelated present flag");
    Expect(!ShouldInjectPresentTearing(1, 0, true, false, true), "Rejects tearing when sync_interval != 0");
    Expect(!ShouldInjectPresentTearing(0, kDxgiPresentTest, true, false, true), "Rejects tearing on DXGI_PRESENT_TEST");
    Expect(!ShouldInjectPresentTearing(0, kDxgiPresentAllowTearing, true, false, true), "Rejects duplicate tearing flag");
    Expect(!ShouldInjectPresentTearing(0, 0, false, false, true), "Rejects tearing when swapchain lacks flag");
    Expect(!ShouldInjectPresentTearing(0, 0, true, true, true), "Rejects tearing in exclusive fullscreen");
    Expect(!ShouldInjectPresentTearing(0, 0, true, false, false), "Rejects tearing when want_allow_tearing=false");
}

} // namespace

int main() {
    TestDx11UpgradeMatrix();
    TestDx12UpgradeMatrix();
    TestResizeBuffersAndSyncInterval();
    TestShouldInjectPresentTearingMatrix();

    if (g_failures == 0) {
        std::cout << "All swapchain_policy tests passed!\n";
        return 0;
    }
    return 1;
}
