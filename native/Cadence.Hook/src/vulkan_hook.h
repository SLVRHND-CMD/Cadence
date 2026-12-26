#pragma once

namespace cadence::vulkan_hook {

bool TryInstall();
bool IsHooked();
void Shutdown();

} // namespace cadence::vulkan_hook
