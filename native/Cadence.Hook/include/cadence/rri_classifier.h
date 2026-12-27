#pragma once

#include "cadence/rri_graph.h"
#include "cadence/rri_model.h"

#include <string>
#include <vector>

namespace cadence::rri {

class RriClassifier {
public:
    [[nodiscard]] std::vector<CandidateClassification> Classify(
        const RriGraph& graph,
        GraphicsApiTag api) const;

    [[nodiscard]] std::string SerializeInventoryJson(
        const RriGraph& graph,
        GraphicsApiTag api) const;

    [[nodiscard]] static const char* ToString(GraphicsApiTag api) noexcept;
    [[nodiscard]] static const char* ToString(ResourceDimension dim) noexcept;
    [[nodiscard]] static const char* ToString(CandidateSemantic semantic) noexcept;
    [[nodiscard]] static const char* ToString(ClassificationConfidence confidence) noexcept;
};

} // namespace cadence::rri
