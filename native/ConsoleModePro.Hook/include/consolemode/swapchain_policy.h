#pragma once

#include <cstdint>

namespace consolemode::policy {

inline constexpr uint32_t kDxgiFlagFrameLatencyWaitableObject = 0x40u;
inline constexpr uint32_t kDxgiFlagAllowTearing = 0x800u;

inline constexpr uint32_t kDxgiPresentTest = 0x1u;
inline constexpr uint32_t kDxgiPresentAllowTearing = 0x200u;

struct SwapChainUpgradeRequest {
    bool is_dx11 = false;
    bool is_dx12 = false;
    bool windowed = false;
    uint32_t sample_count = 1;
    uint32_t buffer_count = 2;
    bool is_srgb_format = false;
    bool is_flip_compatible_format = false;
    bool current_swap_effect_is_flip = false;
    uint32_t current_flags = 0;
    bool tearing_supported = false;
    bool want_flip_model = false;
    bool want_allow_tearing = false;
    bool want_waitable_object = false;
};

struct SwapChainUpgradeDecision {
    bool should_upgrade = false;
    uint32_t target_buffer_count = 2;
    bool use_flip_discard = false;
    bool add_allow_tearing = false;
    bool add_waitable_object = false;
    uint32_t injected_flags_mask = 0;
};

SwapChainUpgradeDecision EvaluateSwapChainUpgrade(const SwapChainUpgradeRequest& req);

uint32_t ComputeResizeBuffersFlags(uint32_t game_flags, uint32_t injected_flags_mask);

uint32_t ComputeEffectiveSyncInterval(
    uint32_t raw_sync_interval,
    uint32_t target_sync_interval,
    bool want_vrr_mode,
    bool want_allow_tearing,
    bool has_allow_tearing,
    bool is_fullscreen,
    uint32_t present_flags);

bool ShouldInjectPresentTearing(
    uint32_t sync_interval,
    uint32_t present_flags,
    bool swapchain_has_tearing,
    bool is_fullscreen,
    bool want_allow_tearing);

} // namespace consolemode::policy
