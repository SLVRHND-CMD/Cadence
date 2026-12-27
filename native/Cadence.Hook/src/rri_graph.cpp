#include "cadence/rri_graph.h"

#include <algorithm>

namespace cadence::rri {

RriGraph::RriGraph() {
    resources_.resize(kMaxResources);
    views_.resize(kMaxViews);
    resource_generations_.assign(kMaxResources, 1u);
    view_generations_.assign(kMaxViews, 1u);
    free_resource_slots_.reserve(kMaxResources);
    free_view_slots_.reserve(kMaxViews);
    live_resource_by_ptr_.reserve(kMaxResources);
    live_view_by_ptr_.reserve(kMaxViews);
    Reset(false);
}

void RriGraph::Reset(bool incomplete_capture) {
    for (uint32_t i = 0; i < kMaxResources; ++i) {
        resources_[i] = ResourceNode{};
        resource_generations_[i] = 1u;
    }
    for (uint32_t i = 0; i < kMaxViews; ++i) {
        views_[i] = ViewNode{};
        view_generations_[i] = 1u;
    }

    free_resource_slots_.clear();
    for (uint32_t i = kMaxResources; i > 0; --i) {
        free_resource_slots_.push_back(i - 1u);
    }
    free_view_slots_.clear();
    for (uint32_t i = kMaxViews; i > 0; --i) {
        free_view_slots_.push_back(i - 1u);
    }

    live_resource_by_ptr_.clear();
    live_view_by_ptr_.clear();
    frame_has_depth_.clear();
    context_has_depth_.clear();

    total_resources_created_ = 0u;
    live_resources_ = 0u;
    live_views_ = 0u;
    resize_epoch_ = 0u;
    dropped_events_ = 0u;
    missed_destroy_count_ = 0u;
    last_frame_seen_ = 0u;
    has_frame_seen_ = false;
    incomplete_capture_ = incomplete_capture;
    device_lost_ = false;
}

bool RriGraph::Ingest(const RriEvent& ev) {
    if (device_lost_) {
        return false;
    }

    if (has_frame_seen_ && ev.frame_index > last_frame_seen_) {
        // Bound per-frame scratch maps so they never grow unboundedly.
        if (frame_has_depth_.size() > 16u) {
            frame_has_depth_.clear();
        }
        context_has_depth_.clear();
        last_frame_seen_ = ev.frame_index;
    } else if (!has_frame_seen_) {
        has_frame_seen_ = true;
        last_frame_seen_ = ev.frame_index;
    }

    switch (ev.kind) {
        case EventKind::CreateResource:
            HandleCreateResource(ev);
            return true;
        case EventKind::DestroyResource:
            HandleDestroyResource(ev);
            return true;
        case EventKind::CreateView:
            HandleCreateView(ev);
            return true;
        case EventKind::DestroyView:
            HandleDestroyView(ev);
            return true;
        case EventKind::BindAttachment:
            HandleBindAttachment(ev);
            return true;
        case EventKind::ResourceTransition:
            return true;
        case EventKind::SwapChainPresent:
            HandleSwapChainPresent(ev);
            return true;
        case EventKind::SwapChainResize:
            HandleSwapChainResize();
            return true;
        case EventKind::DeviceLost:
            MarkDeviceLost();
            return true;
    }

    return false;
}

void RriGraph::MarkDeviceLost() noexcept {
    device_lost_ = true;
}

void RriGraph::SetIncompleteCapture(bool incomplete) noexcept {
    incomplete_capture_ = incomplete;
}

void RriGraph::AddDroppedEvents(uint64_t count) noexcept {
    dropped_events_ += count;
}

ResourceId RriGraph::FindLiveResource(uintptr_t ptr_key) const noexcept {
    if (ptr_key == 0u) {
        return ResourceId{};
    }
    const auto it = live_resource_by_ptr_.find(ptr_key);
    if (it == live_resource_by_ptr_.end()) {
        return ResourceId{};
    }
    const ResourceNode& node = resources_[it->second];
    return node.alive ? node.id : ResourceId{};
}

const ResourceNode* RriGraph::GetResource(ResourceId id) const noexcept {
    if (!id.IsValid() || id.slot >= kMaxResources) {
        return nullptr;
    }
    const ResourceNode& node = resources_[id.slot];
    if (node.id != id) {
        return nullptr;
    }
    return &node;
}

const ViewNode* RriGraph::GetView(ResourceId id) const noexcept {
    if (!id.IsValid() || id.slot >= kMaxViews) {
        return nullptr;
    }
    const ViewNode& view = views_[id.slot];
    if (view.id != id) {
        return nullptr;
    }
    return &view;
}

GraphStats RriGraph::GetStats() const noexcept {
    return GraphStats{
        .live_resources = live_resources_,
        .total_resources_created = total_resources_created_,
        .live_views = live_views_,
        .resize_epoch = resize_epoch_,
        .dropped_events = dropped_events_,
        .missed_destroy_count = missed_destroy_count_,
        .incomplete_capture = incomplete_capture_,
        .device_lost = device_lost_,
    };
}

std::vector<ResourceNode> RriGraph::CollectLiveResources() const {
    std::vector<ResourceNode> out;
    out.reserve(live_resources_);
    for (const auto& [ptr, slot] : live_resource_by_ptr_) {
        (void)ptr;
        const ResourceNode& node = resources_[slot];
        if (node.alive) {
            out.push_back(node);
        }
    }
    std::sort(out.begin(), out.end(), [](const ResourceNode& a, const ResourceNode& b) {
        return a.id.Pack() < b.id.Pack();
    });
    return out;
}

uint32_t RriGraph::AllocateResourceSlot() noexcept {
    if (free_resource_slots_.empty()) {
        return kMaxResources;
    }
    const uint32_t slot = free_resource_slots_.back();
    free_resource_slots_.pop_back();
    return slot;
}

uint32_t RriGraph::AllocateViewSlot() noexcept {
    if (free_view_slots_.empty()) {
        return kMaxViews;
    }
    const uint32_t slot = free_view_slots_.back();
    free_view_slots_.pop_back();
    return slot;
}

void RriGraph::RetireResourceSlot(uint32_t slot, uint64_t frame_index) {
    ResourceNode& node = resources_[slot];
    if (!node.alive) {
        return;
    }
    node.alive = false;
    node.destroyed_frame = frame_index;
    live_resource_by_ptr_.erase(node.ptr_key);
    if (live_resources_ > 0u) {
        --live_resources_;
    }

    uint32_t next_gen = resource_generations_[slot] + 1u;
    if (next_gen == 0u) {
        next_gen = 1u;
    }
    resource_generations_[slot] = next_gen;
    free_resource_slots_.push_back(slot);
}

void RriGraph::RetireViewSlot(uint32_t slot) {
    ViewNode& view = views_[slot];
    if (!view.alive) {
        return;
    }
    view.alive = false;
    live_view_by_ptr_.erase(view.ptr_key);
    if (live_views_ > 0u) {
        --live_views_;
    }

    uint32_t next_gen = view_generations_[slot] + 1u;
    if (next_gen == 0u) {
        next_gen = 1u;
    }
    view_generations_[slot] = next_gen;
    free_view_slots_.push_back(slot);
}

ResourceId RriGraph::ResolveResourceForBind(uintptr_t object_ptr) const noexcept {
    if (object_ptr == 0u) {
        return ResourceId{};
    }

    const auto res_it = live_resource_by_ptr_.find(object_ptr);
    if (res_it != live_resource_by_ptr_.end()) {
        const ResourceNode& node = resources_[res_it->second];
        return node.alive ? node.id : ResourceId{};
    }

    const auto view_it = live_view_by_ptr_.find(object_ptr);
    if (view_it != live_view_by_ptr_.end()) {
        const ViewNode& view = views_[view_it->second];
        if (view.alive && view.parent_resource.IsValid()) {
            const ResourceNode* parent = GetResource(view.parent_resource);
            if (parent != nullptr && parent->alive) {
                return parent->id;
            }
        }
    }

    return ResourceId{};
}

void RriGraph::HandleCreateResource(const RriEvent& ev) {
    if (ev.object_ptr == 0u) {
        return;
    }

    const auto existing = live_resource_by_ptr_.find(ev.object_ptr);
    if (existing != live_resource_by_ptr_.end()) {
        ++missed_destroy_count_;
        RetireResourceSlot(existing->second, ev.frame_index);
    }

    const uint32_t slot = AllocateResourceSlot();
    if (slot == kMaxResources) {
        ++dropped_events_;
        return;
    }

    ResourceNode node{};
    node.id = ResourceId{slot, resource_generations_[slot]};
    node.ptr_key = ev.object_ptr;
    node.device_key = ev.device_key;
    node.desc = ev.desc;
    node.alive = true;
    node.created_frame = ev.frame_index;
    node.resize_epoch = resize_epoch_;

    resources_[slot] = node;
    live_resource_by_ptr_[ev.object_ptr] = slot;
    ++live_resources_;
    ++total_resources_created_;
}

void RriGraph::HandleDestroyResource(const RriEvent& ev) {
    if (ev.object_ptr == 0u) {
        return;
    }
    const auto it = live_resource_by_ptr_.find(ev.object_ptr);
    if (it == live_resource_by_ptr_.end()) {
        return;
    }
    RetireResourceSlot(it->second, ev.frame_index);
}

void RriGraph::HandleCreateView(const RriEvent& ev) {
    if (ev.object_ptr == 0u) {
        return;
    }

    const auto existing = live_view_by_ptr_.find(ev.object_ptr);
    if (existing != live_view_by_ptr_.end()) {
        ++missed_destroy_count_;
        RetireViewSlot(existing->second);
    }

    const uint32_t slot = AllocateViewSlot();
    if (slot == kMaxViews) {
        ++dropped_events_;
        return;
    }

    ViewNode view{};
    view.id = ResourceId{slot, view_generations_[slot]};
    view.ptr_key = ev.object_ptr;
    view.parent_resource = FindLiveResource(ev.parent_ptr);
    view.kind = ev.view_kind;
    view.dxgi_format = ev.dxgi_format;
    view.alive = true;

    views_[slot] = view;
    live_view_by_ptr_[ev.object_ptr] = slot;
    ++live_views_;
}

void RriGraph::HandleDestroyView(const RriEvent& ev) {
    if (ev.object_ptr == 0u) {
        return;
    }
    const auto it = live_view_by_ptr_.find(ev.object_ptr);
    if (it == live_view_by_ptr_.end()) {
        return;
    }
    RetireViewSlot(it->second);
}

void RriGraph::HandleBindAttachment(const RriEvent& ev) {
    const ResourceId res_id = ResolveResourceForBind(ev.object_ptr);
    if (!res_id.IsValid()) {
        return;
    }

    ResourceNode& node = resources_[res_id.slot];
    if (!node.alive || node.id != res_id) {
        return;
    }

    switch (ev.binding_role) {
        case BindingRole::ColorAttachment: {
            ++node.rtv_bind_count;
            node.last_rtv_frame = ev.frame_index;
            node.has_rtv_frame = true;

            if (!node.has_written_frame || node.last_written_frame != ev.frame_index) {
                ++node.written_frame_count;
                node.last_written_frame = ev.frame_index;
                node.has_written_frame = true;
            }

            const bool depth_active = ev.context_key != 0u
                ? context_has_depth_[ev.context_key]
                : (frame_has_depth_.find(ev.frame_index) != frame_has_depth_.end());
            if (depth_active && (!node.has_depth_paired_frame || node.last_depth_paired_frame != ev.frame_index)) {
                ++node.bound_with_depth_count;
                node.last_depth_paired_frame = ev.frame_index;
                node.has_depth_paired_frame = true;
            }
            break;
        }
        case BindingRole::DepthStencilAttachment: {
            ++node.dsv_bind_count;
            if (!node.has_dsv_frame || node.last_dsv_frame != ev.frame_index) {
                ++node.dsv_distinct_frame_count;
            }
            node.last_dsv_frame = ev.frame_index;
            node.has_dsv_frame = true;
            frame_has_depth_[ev.frame_index] = true;
            if (ev.context_key != 0u) {
                context_has_depth_[ev.context_key] = true;
            }

            // Credit any color targets already bound on this same frame before DSV arrived.
            for (const auto& [ptr, slot] : live_resource_by_ptr_) {
                (void)ptr;
                ResourceNode& candidate = resources_[slot];
                if (candidate.alive &&
                    candidate.has_rtv_frame &&
                    candidate.last_rtv_frame == ev.frame_index &&
                    (!candidate.has_depth_paired_frame || candidate.last_depth_paired_frame != ev.frame_index)) {
                    ++candidate.bound_with_depth_count;
                    candidate.last_depth_paired_frame = ev.frame_index;
                    candidate.has_depth_paired_frame = true;
                }
            }
            break;
        }
        case BindingRole::ShaderResource: {
            ++node.srv_bind_count;
            node.last_srv_frame = ev.frame_index;
            node.has_srv_frame = true;

            if (node.has_written_frame &&
                node.last_written_frame + 1u == ev.frame_index &&
                (!node.has_cross_frame_raw_frame || node.last_cross_frame_raw_frame != ev.frame_index)) {
                ++node.cross_frame_read_after_write_count;
                node.last_cross_frame_raw_frame = ev.frame_index;
                node.has_cross_frame_raw_frame = true;
            }
            break;
        }
        case BindingRole::UnorderedAccess: {
            ++node.uav_bind_count;
            node.last_uav_frame = ev.frame_index;
            node.has_uav_frame = true;

            if (!node.has_written_frame || node.last_written_frame != ev.frame_index) {
                ++node.written_frame_count;
                node.last_written_frame = ev.frame_index;
                node.has_written_frame = true;
            }
            break;
        }
        case BindingRole::Unknown:
            break;
    }
}

void RriGraph::HandleSwapChainPresent(const RriEvent& ev) {
    for (const auto& [ptr, slot] : live_resource_by_ptr_) {
        (void)ptr;
        ResourceNode& node = resources_[slot];
        if (!node.alive) {
            continue;
        }
        if (node.has_srv_frame &&
            node.last_srv_frame == ev.frame_index &&
            (!node.has_present_read_frame || node.last_present_read_frame != ev.frame_index)) {
            ++node.read_before_present_count;
            node.last_present_read_frame = ev.frame_index;
            node.has_present_read_frame = true;
        }
    }
}

void RriGraph::HandleSwapChainResize() {
    ++resize_epoch_;
    frame_has_depth_.clear();
    context_has_depth_.clear();
    for (const auto& [ptr, slot] : live_resource_by_ptr_) {
        (void)ptr;
        ResourceNode& node = resources_[slot];
        if (node.alive && node.desc.is_swapchain_backbuffer && node.resize_epoch < resize_epoch_) {
            node.desc.is_swapchain_backbuffer = false;
        }
    }
}

} // namespace cadence::rri
