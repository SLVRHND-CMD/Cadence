#include "cadence/rri_classifier.h"
#include "cadence/rri_graph.h"
#include "cadence/rri_ring_buffer.h"

#include <iostream>
#include <string>

namespace {

using namespace cadence::rri;

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

RriEvent MakeCreateResource(uintptr_t ptr, uint64_t frame, ResourceDesc desc) {
    RriEvent ev{};
    ev.kind = EventKind::CreateResource;
    ev.device_key = 0xD1u;
    ev.object_ptr = ptr;
    ev.frame_index = frame;
    ev.desc = desc;
    return ev;
}

RriEvent MakeDestroyResource(uintptr_t ptr, uint64_t frame) {
    RriEvent ev{};
    ev.kind = EventKind::DestroyResource;
    ev.object_ptr = ptr;
    ev.frame_index = frame;
    return ev;
}

RriEvent MakeCreateView(uintptr_t view_ptr, uintptr_t parent_ptr, ViewKind kind, uint64_t frame) {
    RriEvent ev{};
    ev.kind = EventKind::CreateView;
    ev.object_ptr = view_ptr;
    ev.parent_ptr = parent_ptr;
    ev.view_kind = kind;
    ev.frame_index = frame;
    return ev;
}

RriEvent MakeBind(uintptr_t ptr, BindingRole role, uint64_t frame, uintptr_t ctx = 0xC1u) {
    RriEvent ev{};
    ev.kind = EventKind::BindAttachment;
    ev.object_ptr = ptr;
    ev.binding_role = role;
    ev.frame_index = frame;
    ev.context_key = ctx;
    return ev;
}

const CandidateClassification* FindCandidate(
    const std::vector<CandidateClassification>& list,
    ResourceId id) {
    for (const auto& c : list) {
        if (c.resource_id == id) {
            return &c;
        }
    }
    return nullptr;
}

void TestGenerationalReuseAndMissedDestroy() {
    RriGraph graph;
    ResourceDesc desc{};
    desc.dimension = ResourceDimension::Texture2D;
    desc.width = 1920;
    desc.height = 1080;
    desc.dxgi_format = 10; // R16G16B16A16_FLOAT

    graph.Ingest(MakeCreateResource(0x1000u, 1, desc));
    const ResourceId id1 = graph.FindLiveResource(0x1000u);
    Expect(id1.IsValid(), "First resource ID is valid");

    graph.Ingest(MakeDestroyResource(0x1000u, 2));
    Expect(!graph.FindLiveResource(0x1000u).IsValid(), "Destroyed resource not found live");
    const ResourceNode* stale = graph.GetResource(id1);
    Expect(stale != nullptr && !stale->alive, "Old ResourceId points to retired node");

    graph.Ingest(MakeCreateResource(0x1000u, 3, desc));
    const ResourceId id2 = graph.FindLiveResource(0x1000u);
    Expect(id2.IsValid(), "Reused pointer gets valid ResourceId");
    Expect(id2 != id1, "Reused pointer gets bumped generation");
    Expect(graph.GetResource(id1) == nullptr, "Stale generational ID rejected after reuse");

    // Missed destroy: create on already-live pointer retires previous slot and increments counter
    graph.Ingest(MakeCreateResource(0x1000u, 4, desc));
    const ResourceId id3 = graph.FindLiveResource(0x1000u);
    Expect(id3 != id2, "Missed destroy allocates fresh generation");
    Expect(graph.GetStats().missed_destroy_count == 1u, "missed_destroy_count incremented");
    Expect(graph.GetStats().live_resources == 1u, "Live resource count stays accurate");
}

void TestViewResolutionAndBindingAttribution() {
    RriGraph graph;
    ResourceDesc desc{};
    desc.dimension = ResourceDimension::Texture2D;
    desc.width = 1280;
    desc.height = 720;

    graph.Ingest(MakeCreateResource(0x2000u, 1, desc));
    const ResourceId res_id = graph.FindLiveResource(0x2000u);
    graph.Ingest(MakeCreateView(0xB2000u, 0x2000u, ViewKind::RenderTargetView, 1));
    graph.Ingest(MakeBind(0xB2000u, BindingRole::ColorAttachment, 1));

    const ResourceNode* node = graph.GetResource(res_id);
    Expect(node != nullptr && node->rtv_bind_count == 1u, "View bind attributes to parent resource");
    Expect(graph.GetStats().live_views == 1u, "Live view count incremented");

    RriEvent destroy_view{};
    destroy_view.kind = EventKind::DestroyView;
    destroy_view.object_ptr = 0xB2000u;
    graph.Ingest(destroy_view);
    Expect(graph.GetStats().live_views == 0u, "Destroyed view decrements live_views");
}

void TestSwapChainResizeAndDeviceLost() {
    RriGraph graph;
    ResourceDesc backbuffer{};
    backbuffer.dimension = ResourceDimension::Texture2D;
    backbuffer.width = 1920;
    backbuffer.height = 1080;
    backbuffer.is_swapchain_backbuffer = true;

    graph.Ingest(MakeCreateResource(0x3000u, 1, backbuffer));
    const ResourceId old_bb = graph.FindLiveResource(0x3000u);

    RriEvent resize{};
    resize.kind = EventKind::SwapChainResize;
    resize.frame_index = 2;
    graph.Ingest(resize);

    Expect(graph.GetStats().resize_epoch == 1u, "Resize increments epoch");
    const ResourceNode* old_node = graph.GetResource(old_bb);
    Expect(old_node != nullptr && !old_node->desc.is_swapchain_backbuffer,
           "Resize clears stale swapchain backbuffer flag");

    RriEvent lost{};
    lost.kind = EventKind::DeviceLost;
    lost.frame_index = 3;
    graph.Ingest(lost);
    Expect(graph.GetStats().device_lost, "DeviceLost flag set");
    Expect(!graph.Ingest(MakeCreateResource(0x4000u, 4, backbuffer)),
           "Ingest rejected after DeviceLost");
    Expect(!graph.FindLiveResource(0x4000u).IsValid(), "No resource added after DeviceLost");
}

void TestRingBufferFifoWrapAndOverflow() {
    SpscRingBuffer<int, 4> rb; // Usable slots = Capacity - 1 = 3
    Expect(rb.TryPush(10), "Push 1 succeeds");
    Expect(rb.TryPush(20), "Push 2 succeeds");
    Expect(rb.TryPush(30), "Push 3 succeeds");
    Expect(!rb.TryPush(40), "Push 4 overflows without blocking");
    Expect(rb.DroppedCount() == 1u, "Dropped count tracks overflow");

    int out = 0;
    Expect(rb.TryPop(out) && out == 10, "Pop 1 returns 10");
    Expect(rb.TryPush(40), "Wraparound push succeeds");
    Expect(rb.TryPop(out) && out == 20, "Pop 2 returns 20");
    Expect(rb.TryPop(out) && out == 30, "Pop 3 returns 30");
    Expect(rb.TryPop(out) && out == 40, "Pop 4 returns 40");
    Expect(!rb.TryPop(out), "Empty pop returns false");
}

void TestClassifierRulesAndJsonSerialization() {
    RriGraph graph;
    graph.SetIncompleteCapture(true);
    graph.AddDroppedEvents(7u);

    // 1. Unused 1920x1080 R16G16B16A16_FLOAT texture MUST remain Unknown
    ResourceDesc hdr_desc{};
    hdr_desc.dimension = ResourceDimension::Texture2D;
    hdr_desc.width = 1920;
    hdr_desc.height = 1080;
    hdr_desc.dxgi_format = 10; // R16G16B16A16_FLOAT
    graph.Ingest(MakeCreateResource(0xA001u, 1, hdr_desc));
    const ResourceId unused_id = graph.FindLiveResource(0xA001u);

    // 2. Swapchain backbuffer
    ResourceDesc bb_desc = hdr_desc;
    bb_desc.dxgi_format = 28; // R8G8B8A8_UNORM
    bb_desc.is_swapchain_backbuffer = true;
    graph.Ingest(MakeCreateResource(0xA002u, 1, bb_desc));
    const ResourceId bb_id = graph.FindLiveResource(0xA002u);

    // 3. Depth buffer
    ResourceDesc depth_desc = hdr_desc;
    depth_desc.dxgi_format = 39; // R32_TYPELESS
    graph.Ingest(MakeCreateResource(0xA003u, 1, depth_desc));
    const ResourceId depth_id = graph.FindLiveResource(0xA003u);

    // 4. Scene color (RTV paired with depth, later sampled as SRV)
    graph.Ingest(MakeCreateResource(0xA004u, 1, hdr_desc));
    const ResourceId scene_color_id = graph.FindLiveResource(0xA004u);

    // 5. Temporal history ping-pong (written frame N, read frame N+1 across multiple frames)
    graph.Ingest(MakeCreateResource(0xA005u, 1, hdr_desc));
    const ResourceId history_id = graph.FindLiveResource(0xA005u);

    // 6. Half-res 2-channel velocity-like intermediate without depth pairing
    ResourceDesc vel_desc = hdr_desc;
    vel_desc.width = 960;
    vel_desc.height = 540;
    vel_desc.dxgi_format = 34; // R16G16_FLOAT
    graph.Ingest(MakeCreateResource(0xA006u, 1, vel_desc));
    const ResourceId vel_id = graph.FindLiveResource(0xA006u);

    // Simulate frames 1..3
    for (uint64_t f = 1; f <= 3; ++f) {
        graph.Ingest(MakeBind(0xA004u, BindingRole::ColorAttachment, f));
        graph.Ingest(MakeBind(0xA003u, BindingRole::DepthStencilAttachment, f));
        graph.Ingest(MakeBind(0xA004u, BindingRole::ShaderResource, f));

        if (f > 1) {
            graph.Ingest(MakeBind(0xA005u, BindingRole::ShaderResource, f));
        }
        graph.Ingest(MakeBind(0xA005u, BindingRole::UnorderedAccess, f));

        graph.Ingest(MakeBind(0xA006u, BindingRole::ColorAttachment, f, 0xC2u));
        graph.Ingest(MakeBind(0xA006u, BindingRole::ShaderResource, f, 0xC2u));

        RriEvent present{};
        present.kind = EventKind::SwapChainPresent;
        present.frame_index = f;
        graph.Ingest(present);
    }

    RriClassifier classifier;
    const auto candidates = classifier.Classify(graph, GraphicsApiTag::DirectX11);

    const auto* c_unused = FindCandidate(candidates, unused_id);
    Expect(c_unused != nullptr &&
               c_unused->semantic == CandidateSemantic::Unknown &&
               c_unused->confidence == ClassificationConfidence::Unknown,
           "Unused 1080p HDR texture remains Unknown");

    const auto* c_bb = FindCandidate(candidates, bb_id);
    Expect(c_bb != nullptr &&
               c_bb->semantic == CandidateSemantic::SwapchainOutput &&
               c_bb->confidence == ClassificationConfidence::High,
           "Swapchain backbuffer classified SwapchainOutput (High)");

    const auto* c_depth = FindCandidate(candidates, depth_id);
    Expect(c_depth != nullptr &&
               c_depth->semantic == CandidateSemantic::DepthCandidate &&
               c_depth->confidence == ClassificationConfidence::High,
           "Depth DSV across 3 frames classified DepthCandidate (High)");

    const auto* c_scene = FindCandidate(candidates, scene_color_id);
    Expect(c_scene != nullptr &&
               c_scene->semantic == CandidateSemantic::SceneColorCandidate &&
               c_scene->confidence == ClassificationConfidence::Medium,
           "HDR RTV paired with depth + SRV classified SceneColorCandidate (Medium)");

    const auto* c_hist = FindCandidate(candidates, history_id);
    Expect(c_hist != nullptr &&
               c_hist->semantic == CandidateSemantic::TemporalHistoryCandidate &&
               c_hist->confidence == ClassificationConfidence::Medium,
           "Cross-frame write->read resource classified TemporalHistoryCandidate (Medium)");

    const auto* c_vel = FindCandidate(candidates, vel_id);
    Expect(c_vel != nullptr &&
               c_vel->semantic == CandidateSemantic::PostProcessCandidate,
           "2-channel float intermediate stays conservative PostProcessCandidate (never High velocity)");

    const std::string json = classifier.SerializeInventoryJson(graph, GraphicsApiTag::DirectX11);
    Expect(json.find("\"incomplete_capture\":true") != std::string::npos, "JSON contains incomplete_capture");
    Expect(json.find("\"dropped_events\":7") != std::string::npos, "JSON contains dropped_events");
    Expect(json.find("\"candidates\":[") != std::string::npos, "JSON contains candidates array");
    Expect(json.find("\"SwapchainOutput\"") != std::string::npos, "JSON contains SwapchainOutput");
    Expect(json.find("\"TemporalHistoryCandidate\"") != std::string::npos, "JSON contains TemporalHistoryCandidate");
}

} // namespace

int main() {
    TestGenerationalReuseAndMissedDestroy();
    TestViewResolutionAndBindingAttribution();
    TestSwapChainResizeAndDeviceLost();
    TestRingBufferFifoWrapAndOverflow();
    TestClassifierRulesAndJsonSerialization();

    if (g_failures > 0) {
        std::cerr << g_failures << " test assertion(s) failed.\n";
        return 1;
    }

    std::cout << "All rri_graph_tests passed.\n";
    return 0;
}
