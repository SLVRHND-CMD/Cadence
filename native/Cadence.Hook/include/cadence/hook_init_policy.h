#pragma once

#include <cstdint>

namespace cadence::init_policy {

enum class HookInitPhase : uint32_t {
    NotStarted = 0,
    AttachFailed = 1,
    ThreadPending = 2,
    RuntimeInitFailed = 3,
    Running = 4,
    Detaching = 5,
};

enum class AttachFailureReason : uint32_t {
    None = 0,
    ShutdownEventFailed = 1,
    ModulePinFailed = 2,
    InitThreadFailed = 3,
    AlreadyAttempted = 4,
};

struct AttachDecision {
    bool allow_attach;
    bool should_close_shutdown_event;
    bool module_remains_pinned;
    HookInitPhase next_phase;
    AttachFailureReason failure_reason;
};

constexpr bool IsTerminalFailure(HookInitPhase phase) noexcept {
    return phase == HookInitPhase::AttachFailed ||
           phase == HookInitPhase::RuntimeInitFailed;
}

constexpr AttachDecision EvaluateProcessAttach(
    bool already_attempted,
    bool shutdown_event_created,
    bool module_pinned,
    bool init_thread_created) noexcept {
    if (already_attempted) {
        return {
            false,
            false,
            module_pinned,
            HookInitPhase::AttachFailed,
            AttachFailureReason::AlreadyAttempted,
        };
    }
    if (!shutdown_event_created) {
        return {
            false,
            false,
            false,
            HookInitPhase::AttachFailed,
            AttachFailureReason::ShutdownEventFailed,
        };
    }
    if (!module_pinned) {
        return {
            false,
            true,
            false,
            HookInitPhase::AttachFailed,
            AttachFailureReason::ModulePinFailed,
        };
    }
    if (!init_thread_created) {
        // Module was already pinned via GET_MODULE_HANDLE_EX_FLAG_PIN and remains
        // mapped in an inert state until process exit.
        return {
            false,
            true,
            true,
            HookInitPhase::AttachFailed,
            AttachFailureReason::InitThreadFailed,
        };
    }
    return {
        true,
        false,
        true,
        HookInitPhase::ThreadPending,
        AttachFailureReason::None,
    };
}

constexpr HookInitPhase EvaluateRuntimeInit(
    HookInitPhase current,
    bool runtime_initialized) noexcept {
    if (current == HookInitPhase::Detaching || IsTerminalFailure(current)) {
        return current;
    }
    return runtime_initialized
        ? HookInitPhase::Running
        : HookInitPhase::RuntimeInitFailed;
}

constexpr HookInitPhase EvaluateProcessDetach(HookInitPhase current) noexcept {
    if (IsTerminalFailure(current)) {
        return current;
    }
    return HookInitPhase::Detaching;
}

constexpr bool IsHookReady(HookInitPhase phase) noexcept {
    return phase == HookInitPhase::Running;
}

} // namespace cadence::init_policy
