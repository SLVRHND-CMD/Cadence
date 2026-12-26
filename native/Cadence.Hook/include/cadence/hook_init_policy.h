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
};

struct AttachDecision {
    bool allow_attach;
    bool should_close_shutdown_event;
    HookInitPhase next_phase;
    AttachFailureReason failure_reason;
};

constexpr AttachDecision EvaluateProcessAttach(
    bool shutdown_event_created,
    bool module_pinned,
    bool init_thread_created) noexcept {
    if (!shutdown_event_created) {
        return {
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
            HookInitPhase::AttachFailed,
            AttachFailureReason::ModulePinFailed,
        };
    }
    if (!init_thread_created) {
        return {
            false,
            true,
            HookInitPhase::AttachFailed,
            AttachFailureReason::InitThreadFailed,
        };
    }
    return {
        true,
        false,
        HookInitPhase::ThreadPending,
        AttachFailureReason::None,
    };
}

constexpr HookInitPhase EvaluateRuntimeInit(
    HookInitPhase current,
    bool runtime_initialized) noexcept {
    if (current == HookInitPhase::Detaching) {
        return HookInitPhase::Detaching;
    }
    return runtime_initialized
        ? HookInitPhase::Running
        : HookInitPhase::RuntimeInitFailed;
}

constexpr bool IsHookReady(HookInitPhase phase) noexcept {
    return phase == HookInitPhase::Running;
}

} // namespace cadence::init_policy
