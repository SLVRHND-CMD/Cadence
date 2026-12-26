#pragma once

namespace cadence::opengl_hook {

bool TryInstall();
bool IsHooked();
void Shutdown();

} // namespace cadence::opengl_hook
