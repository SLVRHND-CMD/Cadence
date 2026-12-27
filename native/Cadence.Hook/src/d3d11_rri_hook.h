#pragma once

#include <cstdint>
#include <string>

struct IDXGISwapChain;
struct ID3D11Device;

namespace cadence::d3d11_rri {

class ScopedInternalGuard {
public:
    ScopedInternalGuard() noexcept;
    ~ScopedInternalGuard() noexcept;

    ScopedInternalGuard(const ScopedInternalGuard&) = delete;
    ScopedInternalGuard& operator=(const ScopedInternalGuard&) = delete;

private:
    bool active_ = false;
};

void OnD3D11Present(IDXGISwapChain* swap_chain, ID3D11Device* device, uint64_t frame_index);
void OnSwapChainResize(uint64_t frame_index);
void OnDeviceLost(uint64_t frame_index);
bool ExportInventoryJson(std::string& out_json);
void Shutdown();

} // namespace cadence::d3d11_rri
