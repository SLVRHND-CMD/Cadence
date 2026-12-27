#pragma once

#include "cadence/rri_model.h"

#include <array>
#include <cstdint>
#include <unordered_map>
#include <vector>

namespace cadence::rri {

class RriGraph {
public:
    static constexpr uint32_t kMaxResources = 4096;
    static constexpr uint32_t kMaxViews = 8192;

    RriGraph();

    void Reset(bool incomplete_capture = false);
    bool Ingest(const RriEvent& ev);

    void MarkDeviceLost() noexcept;
    void SetIncompleteCapture(bool incomplete) noexcept;
    void AddDroppedEvents(uint64_t count) noexcept;

    [[nodiscard]] ResourceId FindLiveResource(uintptr_t ptr_key) const noexcept;
    [[nodiscard]] const ResourceNode* GetResource(ResourceId id) const noexcept;
    [[nodiscard]] const ViewNode* GetView(ResourceId id) const noexcept;
    [[nodiscard]] GraphStats GetStats() const noexcept;
    [[nodiscard]] std::vector<ResourceNode> CollectLiveResources() const;

private:
    struct FramePassState {
        bool has_depth_bound = false;
        std::vector<ResourceId> color_targets_this_frame;
    };

    uint32_t AllocateResourceSlot() noexcept;
    uint32_t AllocateViewSlot() noexcept;
    void RetireResourceSlot(uint32_t slot, uint64_t frame_index);
    void RetireViewSlot(uint32_t slot);
    ResourceId ResolveResourceForBind(uintptr_t object_ptr) const noexcept;

    void HandleCreateResource(const RriEvent& ev);
    void HandleDestroyResource(const RriEvent& ev);
    void HandleCreateView(const RriEvent& ev);
    void HandleDestroyView(const RriEvent& ev);
    void HandleBindAttachment(const RriEvent& ev);
    void HandleSwapChainPresent(const RriEvent& ev);
    void HandleSwapChainResize();

    std::vector<ResourceNode> resources_;
    std::vector<ViewNode> views_;
    std::vector<uint32_t> resource_generations_;
    std::vector<uint32_t> view_generations_;
    std::vector<uint32_t> free_resource_slots_;
    std::vector<uint32_t> free_view_slots_;

    std::unordered_map<uintptr_t, uint32_t> live_resource_by_ptr_;
    std::unordered_map<uintptr_t, uint32_t> live_view_by_ptr_;
    std::unordered_map<uint64_t, bool> frame_has_depth_;
    std::unordered_map<uintptr_t, bool> context_has_depth_;

    uint64_t total_resources_created_ = 0;
    uint32_t live_resources_ = 0;
    uint32_t live_views_ = 0;
    uint32_t resize_epoch_ = 0;
    uint64_t dropped_events_ = 0;
    uint64_t missed_destroy_count_ = 0;
    uint64_t last_frame_seen_ = 0;
    bool has_frame_seen_ = false;
    bool incomplete_capture_ = false;
    bool device_lost_ = false;
};

} // namespace cadence::rri
