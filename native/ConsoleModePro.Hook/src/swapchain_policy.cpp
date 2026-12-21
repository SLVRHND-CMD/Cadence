#include "consolemode/swapchain_policy.h"

namespace consolemode::policy {

SwapChainUpgradeDecision EvaluateSwapChainUpgrade(const SwapChainUpgradeRequest& req) {
    SwapChainUpgradeDecision decision{};
    decision.target_buffer_count = req.buffer_count;

    if (!req.windowed || (!req.is_dx11 && !req.is_dx12)) {
        return decision;
    }

    if (req.is_dx12) {
        if (!req.want_allow_tearing && !req.want_waitable_object) {
            return decision;
        }

        decision.use_flip_discard = false;
        decision.target_buffer_count = req.buffer_count < 2u ? 2u : req.buffer_count;

        if (req.want_allow_tearing && req.tearing_supported) {
            decision.add_allow_tearing = true;
            if ((req.current_flags & kDxgiFlagAllowTearing) == 0u) {
                decision.injected_flags_mask |= kDxgiFlagAllowTearing;
            }
        }

        if (req.want_waitable_object) {
            decision.add_waitable_object = true;
            if ((req.current_flags & kDxgiFlagFrameLatencyWaitableObject) == 0u) {
                decision.injected_flags_mask |= kDxgiFlagFrameLatencyWaitableObject;
            }
        }

        decision.should_upgrade = decision.injected_flags_mask != 0u ||
                                  decision.target_buffer_count != req.buffer_count;
        return decision;
    }

    // Flip model upgrades are strictly scoped to windowed, non-MSAA DX11 swapchains
    // with compatible non-sRGB formats.
    if (req.sample_count > 1u ||
        req.is_srgb_format ||
        !req.is_flip_compatible_format) {
        return decision;
    }

    if (!req.want_flip_model && !req.want_allow_tearing && !req.want_waitable_object) {
        return decision;
    }

    // Do not silently force a Blt->Flip model upgrade if the user explicitly turned off ForceFlipModel.
    if (!req.current_swap_effect_is_flip && !req.want_flip_model) {
        return decision;
    }

    decision.use_flip_discard = !req.current_swap_effect_is_flip;
    decision.target_buffer_count = req.buffer_count < 2u ? 2u : req.buffer_count;

    if (req.want_allow_tearing && req.tearing_supported) {
        decision.add_allow_tearing = true;
        if ((req.current_flags & kDxgiFlagAllowTearing) == 0u) {
            decision.injected_flags_mask |= kDxgiFlagAllowTearing;
        }
    }

    if (req.want_waitable_object) {
        decision.add_waitable_object = true;
        if ((req.current_flags & kDxgiFlagFrameLatencyWaitableObject) == 0u) {
            decision.injected_flags_mask |= kDxgiFlagFrameLatencyWaitableObject;
        }
    }

    decision.should_upgrade = decision.use_flip_discard ||
                              decision.injected_flags_mask != 0u ||
                              decision.target_buffer_count != req.buffer_count;
    return decision;
}

uint32_t ComputeResizeBuffersFlags(uint32_t game_flags, uint32_t injected_flags_mask) {
    return game_flags | injected_flags_mask;
}

uint32_t ComputeEffectiveSyncInterval(
    uint32_t raw_sync_interval,
    uint32_t target_sync_interval,
    bool want_vrr_mode,
    bool want_allow_tearing,
    bool has_allow_tearing,
    bool is_fullscreen,
    uint32_t present_flags) {
    if ((present_flags & kDxgiPresentTest) != 0u) {
        return raw_sync_interval;
    }

    if (want_vrr_mode && want_allow_tearing && has_allow_tearing && !is_fullscreen) {
        return 0u;
    }

    if (!want_vrr_mode && target_sync_interval >= 1u && target_sync_interval <= 4u) {
        return target_sync_interval;
    }

    return raw_sync_interval;
}

bool ShouldInjectPresentTearing(
    uint32_t sync_interval,
    uint32_t present_flags,
    bool swapchain_has_tearing,
    bool is_fullscreen,
    bool want_allow_tearing) {
    return want_allow_tearing &&
           swapchain_has_tearing &&
           !is_fullscreen &&
           sync_interval == 0u &&
           (present_flags & kDxgiPresentTest) == 0u &&
           (present_flags & kDxgiPresentAllowTearing) == 0u;
}

} // namespace consolemode::policy
