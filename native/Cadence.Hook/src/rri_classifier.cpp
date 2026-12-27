#include "cadence/rri_classifier.h"

#include <sstream>

namespace cadence::rri {
namespace {

constexpr uint32_t kDxgiFormatR16G16Float = 34u;
constexpr uint32_t kDxgiFormatR16G16Snorm = 37u;
constexpr uint32_t kDxgiFormatR32G32Float = 16u;

bool IsTwoChannelFloatOrSnorm(uint32_t dxgi_format) noexcept {
    return dxgi_format == kDxgiFormatR16G16Float ||
           dxgi_format == kDxgiFormatR16G16Snorm ||
           dxgi_format == kDxgiFormatR32G32Float;
}

std::string EscapeJson(const std::string& input) {
    std::string out;
    out.reserve(input.size() + 8u);
    for (char ch : input) {
        switch (ch) {
            case '\"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                out.push_back(ch);
                break;
        }
    }
    return out;
}

void AppendStringArray(std::ostringstream& os, const std::vector<std::string>& items) {
    os << '[';
    for (size_t i = 0; i < items.size(); ++i) {
        if (i > 0u) {
            os << ',';
        }
        os << '"' << EscapeJson(items[i]) << '"';
    }
    os << ']';
}

} // namespace

std::vector<CandidateClassification> RriClassifier::Classify(
    const RriGraph& graph,
    GraphicsApiTag api) const {
    (void)api;
    const std::vector<ResourceNode> live = graph.CollectLiveResources();
    std::vector<CandidateClassification> results;
    results.reserve(live.size());

    for (const ResourceNode& node : live) {
        CandidateClassification cls{};
        cls.resource_id = node.id;

        // 1. Direct swapchain output association (highest certainty).
        if (node.desc.is_swapchain_backbuffer) {
            cls.semantic = CandidateSemantic::SwapchainOutput;
            cls.confidence = ClassificationConfidence::High;
            cls.evidence.push_back("Resource tagged as swapchain backbuffer in current resize epoch.");
            cls.unknowns.push_back("Final composition/overlay intent is outside swapchain metadata.");
            results.push_back(std::move(cls));
            continue;
        }

        // 2. Depth-stencil attachment usage.
        if (node.dsv_bind_count > 0u) {
            cls.semantic = CandidateSemantic::DepthCandidate;
            cls.confidence = node.dsv_distinct_frame_count >= 2u
                ? ClassificationConfidence::High
                : ClassificationConfidence::Medium;
            cls.evidence.push_back(
                "Bound as depth-stencil attachment " + std::to_string(node.dsv_bind_count) +
                " time(s) across " + std::to_string(node.dsv_distinct_frame_count) + " frame(s).");
            if (node.srv_bind_count > 0u) {
                cls.evidence.push_back(
                    "Also sampled as SRV " + std::to_string(node.srv_bind_count) + " time(s).");
            }
            cls.unknowns.push_back("Could be primary scene depth, shadow map, or secondary pre-pass depth.");
            results.push_back(std::move(cls));
            continue;
        }

        // 3. Cross-frame write-then-read ping-pong pattern (temporal history candidate).
        if (node.cross_frame_read_after_write_count >= 2u &&
            (node.rtv_bind_count > 0u || node.uav_bind_count > 0u) &&
            node.srv_bind_count > 0u) {
            cls.semantic = CandidateSemantic::TemporalHistoryCandidate;
            cls.confidence = ClassificationConfidence::Medium;
            cls.evidence.push_back(
                "Written as RTV/UAV in frame N and sampled as SRV in frame N+1 (" +
                std::to_string(node.cross_frame_read_after_write_count) + " cross-frame transition(s)).");
            cls.unknowns.push_back("Cannot distinguish TAA history from exposure, SSAO, volumetric, or GI history.");
            results.push_back(std::move(cls));
            continue;
        }

        // 4. Color output paired with depth and later sampled as SRV (scene color candidate).
        if (node.rtv_bind_count > 0u && node.srv_bind_count > 0u && node.bound_with_depth_count > 0u) {
            cls.semantic = CandidateSemantic::SceneColorCandidate;
            cls.confidence = ClassificationConfidence::Medium;
            cls.evidence.push_back(
                "Bound as RTV alongside a depth attachment in " +
                std::to_string(node.bound_with_depth_count) + " frame(s) and later sampled as SRV.");
            cls.unknowns.push_back("Could be pre-tonemap scene color, transparency buffer, or reflection target.");
            results.push_back(std::move(cls));
            continue;
        }

        // 5. Post-process / compute intermediate without depth pairing.
        if ((node.uav_bind_count > 0u || node.rtv_bind_count > 0u) &&
            node.srv_bind_count > 0u &&
            node.bound_with_depth_count == 0u) {
            cls.semantic = CandidateSemantic::PostProcessCandidate;
            cls.confidence = node.read_before_present_count > 0u
                ? ClassificationConfidence::Medium
                : ClassificationConfidence::Low;
            cls.evidence.push_back(
                "Written as RTV/UAV without depth attachment and sampled as SRV (" +
                std::to_string(node.srv_bind_count) + " read(s)).");
            if (IsTwoChannelFloatOrSnorm(node.desc.dxgi_format)) {
                cls.unknowns.push_back(
                    "2-channel float/SNORM format may hold velocity/motion vectors, but role cannot be proven without capture or engine integration.");
            } else {
                cls.unknowns.push_back("Exact pass effect (bloom, tone map, DOF, UI composite, upscaler) is unknown.");
            }
            results.push_back(std::move(cls));
            continue;
        }

        // 6. Strict anti-heuristic rule: never classify from dimensions or format alone.
        cls.semantic = CandidateSemantic::Unknown;
        cls.confidence = ClassificationConfidence::Unknown;
        cls.unknowns.push_back("Insufficient binding/usage evidence; dimensions and format alone are never used for classification.");
        results.push_back(std::move(cls));
    }

    return results;
}

std::string RriClassifier::SerializeInventoryJson(
    const RriGraph& graph,
    GraphicsApiTag api) const {
    const GraphStats stats = graph.GetStats();
    const std::vector<ResourceNode> live = graph.CollectLiveResources();
    const std::vector<CandidateClassification> candidates = Classify(graph, api);

    std::ostringstream os;
    os << '{';
    os << "\"api\":\"" << ToString(api) << "\",";
    os << "\"incomplete_capture\":" << (stats.incomplete_capture ? "true" : "false") << ',';
    os << "\"device_lost\":" << (stats.device_lost ? "true" : "false") << ',';
    os << "\"resize_epoch\":" << stats.resize_epoch << ',';
    os << "\"live_resources\":" << stats.live_resources << ',';
    os << "\"total_resources_created\":" << stats.total_resources_created << ',';
    os << "\"live_views\":" << stats.live_views << ',';
    os << "\"dropped_events\":" << stats.dropped_events << ',';
    os << "\"missed_destroy_count\":" << stats.missed_destroy_count << ',';

    os << "\"resources\":[";
    for (size_t i = 0; i < live.size(); ++i) {
        if (i > 0u) {
            os << ',';
        }
        const ResourceNode& r = live[i];
        os << '{'
           << "\"id\":" << r.id.Pack() << ','
           << "\"slot\":" << r.id.slot << ','
           << "\"generation\":" << r.id.generation << ','
           << "\"dimension\":\"" << ToString(r.desc.dimension) << "\","
           << "\"width\":" << r.desc.width << ','
           << "\"height\":" << r.desc.height << ','
           << "\"depth\":" << r.desc.depth << ','
           << "\"sample_count\":" << r.desc.sample_count << ','
           << "\"dxgi_format\":" << r.desc.dxgi_format << ','
           << "\"bind_flags\":" << r.desc.bind_flags << ','
           << "\"is_swapchain_backbuffer\":" << (r.desc.is_swapchain_backbuffer ? "true" : "false") << ','
           << "\"rtv_binds\":" << r.rtv_bind_count << ','
           << "\"dsv_binds\":" << r.dsv_bind_count << ','
           << "\"srv_binds\":" << r.srv_bind_count << ','
           << "\"uav_binds\":" << r.uav_bind_count
           << '}';
    }
    os << "],";

    os << "\"candidates\":[";
    for (size_t i = 0; i < candidates.size(); ++i) {
        if (i > 0u) {
            os << ',';
        }
        const CandidateClassification& c = candidates[i];
        os << '{'
           << "\"resource_id\":" << c.resource_id.Pack() << ','
           << "\"semantic\":\"" << ToString(c.semantic) << "\","
           << "\"confidence\":\"" << ToString(c.confidence) << "\","
           << "\"evidence\":";
        AppendStringArray(os, c.evidence);
        os << ",\"unknowns\":";
        AppendStringArray(os, c.unknowns);
        os << '}';
    }
    os << "]}";
    return os.str();
}

const char* RriClassifier::ToString(GraphicsApiTag api) noexcept {
    switch (api) {
        case GraphicsApiTag::DirectX11: return "DirectX11";
        case GraphicsApiTag::DirectX12: return "DirectX12";
        case GraphicsApiTag::Vulkan: return "Vulkan";
        case GraphicsApiTag::OpenGL: return "OpenGL";
        default: return "Unknown";
    }
}

const char* RriClassifier::ToString(ResourceDimension dim) noexcept {
    switch (dim) {
        case ResourceDimension::Texture1D: return "Texture1D";
        case ResourceDimension::Texture2D: return "Texture2D";
        case ResourceDimension::Texture3D: return "Texture3D";
        case ResourceDimension::Buffer: return "Buffer";
        default: return "Unknown";
    }
}

const char* RriClassifier::ToString(CandidateSemantic semantic) noexcept {
    switch (semantic) {
        case CandidateSemantic::SwapchainOutput: return "SwapchainOutput";
        case CandidateSemantic::SceneColorCandidate: return "SceneColorCandidate";
        case CandidateSemantic::DepthCandidate: return "DepthCandidate";
        case CandidateSemantic::VelocityCandidate: return "VelocityCandidate";
        case CandidateSemantic::TemporalHistoryCandidate: return "TemporalHistoryCandidate";
        case CandidateSemantic::PostProcessCandidate: return "PostProcessCandidate";
        default: return "Unknown";
    }
}

const char* RriClassifier::ToString(ClassificationConfidence confidence) noexcept {
    switch (confidence) {
        case ClassificationConfidence::Low: return "Low";
        case ClassificationConfidence::Medium: return "Medium";
        case ClassificationConfidence::High: return "High";
        default: return "Unknown";
    }
}

} // namespace cadence::rri
