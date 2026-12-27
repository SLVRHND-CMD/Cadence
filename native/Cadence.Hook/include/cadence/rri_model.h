#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace cadence::rri {

struct ResourceId {
    uint32_t slot = 0;
    uint32_t generation = 0;

    [[nodiscard]] constexpr bool IsValid() const noexcept {
        return generation != 0u;
    }

    [[nodiscard]] constexpr uint64_t Pack() const noexcept {
        return (static_cast<uint64_t>(generation) << 32) | static_cast<uint64_t>(slot);
    }

    constexpr bool operator==(const ResourceId&) const noexcept = default;
};

enum class GraphicsApiTag : uint8_t {
    Unknown = 0,
    DirectX11 = 1,
    DirectX12 = 2,
    Vulkan = 3,
    OpenGL = 4,
};

enum class ResourceDimension : uint8_t {
    Unknown = 0,
    Texture1D = 1,
    Texture2D = 2,
    Texture3D = 3,
    Buffer = 4,
};

enum class ViewKind : uint8_t {
    Unknown = 0,
    RenderTargetView = 1,
    DepthStencilView = 2,
    ShaderResourceView = 3,
    UnorderedAccessView = 4,
};

enum class BindingRole : uint8_t {
    Unknown = 0,
    ColorAttachment = 1,
    DepthStencilAttachment = 2,
    ShaderResource = 3,
    UnorderedAccess = 4,
};

enum class CandidateSemantic : uint8_t {
    Unknown = 0,
    SwapchainOutput = 1,
    SceneColorCandidate = 2,
    DepthCandidate = 3,
    VelocityCandidate = 4,
    TemporalHistoryCandidate = 5,
    PostProcessCandidate = 6,
};

enum class ClassificationConfidence : uint8_t {
    Unknown = 0,
    Low = 1,
    Medium = 2,
    High = 3,
};

enum class EventKind : uint8_t {
    CreateResource = 0,
    DestroyResource = 1,
    CreateView = 2,
    DestroyView = 3,
    BindAttachment = 4,
    ResourceTransition = 5,
    SwapChainPresent = 6,
    SwapChainResize = 7,
    DeviceLost = 8,
};

struct ResourceDesc {
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t depth = 1;
    uint32_t mip_levels = 1;
    uint32_t array_size = 1;
    uint32_t sample_count = 1;
    uint32_t dxgi_format = 0;
    uint32_t bind_flags = 0;
    uint32_t usage = 0;
    uint32_t misc_flags = 0;
    ResourceDimension dimension = ResourceDimension::Unknown;
    bool is_swapchain_backbuffer = false;
};

// Fixed-size POD event suitable for lock-free ring buffers without heap allocation.
struct RriEvent {
    EventKind kind = EventKind::CreateResource;
    ViewKind view_kind = ViewKind::Unknown;
    BindingRole binding_role = BindingRole::Unknown;
    uint8_t reserved = 0;
    uint32_t slot_index = 0;
    uint32_t thread_id = 0;
    uint32_t dxgi_format = 0;
    uint64_t frame_index = 0;
    uintptr_t device_key = 0;
    uintptr_t context_key = 0;
    uintptr_t object_ptr = 0;
    uintptr_t parent_ptr = 0;
    ResourceDesc desc{};
};

struct ResourceNode {
    ResourceId id{};
    uintptr_t ptr_key = 0;
    uintptr_t device_key = 0;
    ResourceDesc desc{};
    bool alive = false;
    uint64_t created_frame = 0;
    uint64_t destroyed_frame = 0;
    uint32_t resize_epoch = 0;

    uint32_t rtv_bind_count = 0;
    uint32_t dsv_bind_count = 0;
    uint32_t srv_bind_count = 0;
    uint32_t uav_bind_count = 0;

    uint64_t last_rtv_frame = 0;
    uint64_t last_dsv_frame = 0;
    uint64_t last_srv_frame = 0;
    uint64_t last_uav_frame = 0;
    bool has_rtv_frame = false;
    bool has_dsv_frame = false;
    bool has_srv_frame = false;
    bool has_uav_frame = false;

    uint32_t bound_with_depth_count = 0;
    uint32_t cross_frame_read_after_write_count = 0;
    uint32_t read_before_present_count = 0;
    uint32_t written_frame_count = 0;
    uint32_t dsv_distinct_frame_count = 0;
    uint64_t last_written_frame = 0;
    bool has_written_frame = false;
    uint64_t last_depth_paired_frame = 0;
    bool has_depth_paired_frame = false;
    uint64_t last_present_read_frame = 0;
    bool has_present_read_frame = false;
    uint64_t last_cross_frame_raw_frame = 0;
    bool has_cross_frame_raw_frame = false;
};

struct ViewNode {
    ResourceId id{};
    uintptr_t ptr_key = 0;
    ResourceId parent_resource{};
    ViewKind kind = ViewKind::Unknown;
    uint32_t dxgi_format = 0;
    bool alive = false;
};

struct CandidateClassification {
    ResourceId resource_id{};
    CandidateSemantic semantic = CandidateSemantic::Unknown;
    ClassificationConfidence confidence = ClassificationConfidence::Unknown;
    std::vector<std::string> evidence;
    std::vector<std::string> unknowns;
};

struct GraphStats {
    uint32_t live_resources = 0;
    uint64_t total_resources_created = 0;
    uint32_t live_views = 0;
    uint32_t resize_epoch = 0;
    uint64_t dropped_events = 0;
    uint64_t missed_destroy_count = 0;
    bool incomplete_capture = false;
    bool device_lost = false;
};

} // namespace cadence::rri
