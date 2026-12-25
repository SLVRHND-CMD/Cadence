#pragma once

namespace consolemode::xinput_hook {

// RAII guard allowing the current thread (overlay chord polling & ImGui Win32 gamepad nav)
// to read real XInput state while game calls are suppressed.
class ScopedOverlayXInputAllow {
public:
    ScopedOverlayXInputAllow();
    ~ScopedOverlayXInputAllow();

    ScopedOverlayXInputAllow(const ScopedOverlayXInputAllow&) = delete;
    ScopedOverlayXInputAllow& operator=(const ScopedOverlayXInputAllow&) = delete;

private:
    bool prev_ = false;
};

// Hooks XInputGetState (and ordinal 100 XInputGetStateEx) on already-loaded XInput DLLs.
// Safe to call repeatedly during late-load polling.
void TryInstall();

// Returns true once at least one XInput DLL export has been hooked.
bool IsHooked();

// Clears internal hook tracking state during explicit dynamic unload.
void Shutdown();

} // namespace consolemode::xinput_hook
