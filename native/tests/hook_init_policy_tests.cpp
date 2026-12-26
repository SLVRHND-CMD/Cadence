#include "cadence/hook_init_policy.h"

#include <iostream>

namespace {

int g_failures = 0;

void Expect(bool condition, const char* message) {
    if (!condition) {
        std::cerr << "FAIL: " << message << "\n";
        ++g_failures;
    }
}

void TestEvaluateProcessAttach() {
    using cadence::init_policy::AttachFailureReason;
    using cadence::init_policy::EvaluateProcessAttach;
    using cadence::init_policy::HookInitPhase;
    using cadence::init_policy::IsHookReady;
    using cadence::init_policy::IsTerminalFailure;

    const auto no_event = EvaluateProcessAttach(false, false, false, false);
    Expect(!no_event.allow_attach, "missing shutdown event must deny attach");
    Expect(!no_event.should_close_shutdown_event, "missing shutdown event must not close handle");
    Expect(!no_event.module_remains_pinned, "missing shutdown event leaves module unpinned");
    Expect(no_event.next_phase == HookInitPhase::AttachFailed, "missing shutdown event sets AttachFailed");
    Expect(no_event.failure_reason == AttachFailureReason::ShutdownEventFailed, "reason is ShutdownEventFailed");
    Expect(IsTerminalFailure(no_event.next_phase), "AttachFailed is terminal");
    Expect(!IsHookReady(no_event.next_phase), "AttachFailed is not ready");

    const auto no_event_other_true = EvaluateProcessAttach(false, false, true, true);
    Expect(!no_event_other_true.allow_attach, "missing shutdown event denies attach even if flags true");
    Expect(no_event_other_true.failure_reason == AttachFailureReason::ShutdownEventFailed, "event failure takes precedence");

    const auto pin_failed = EvaluateProcessAttach(false, true, false, false);
    Expect(!pin_failed.allow_attach, "pin failure must deny attach");
    Expect(pin_failed.should_close_shutdown_event, "pin failure must close created shutdown event");
    Expect(!pin_failed.module_remains_pinned, "pin failure leaves module unpinned");
    Expect(pin_failed.next_phase == HookInitPhase::AttachFailed, "pin failure sets AttachFailed");
    Expect(pin_failed.failure_reason == AttachFailureReason::ModulePinFailed, "reason is ModulePinFailed");

    const auto thread_failed = EvaluateProcessAttach(false, true, true, false);
    Expect(!thread_failed.allow_attach, "CreateThread failure must deny attach");
    Expect(thread_failed.should_close_shutdown_event, "CreateThread failure must close shutdown event");
    Expect(thread_failed.module_remains_pinned, "CreateThread failure after pin records module remains pinned inert");
    Expect(thread_failed.next_phase == HookInitPhase::AttachFailed, "CreateThread failure sets AttachFailed");
    Expect(thread_failed.failure_reason == AttachFailureReason::InitThreadFailed, "reason is InitThreadFailed");
    Expect(!IsHookReady(thread_failed.next_phase), "CreateThread failure is not ready");

    const auto repeat_attach = EvaluateProcessAttach(true, true, true, true);
    Expect(!repeat_attach.allow_attach, "repeat attach must be refused");
    Expect(!repeat_attach.should_close_shutdown_event, "repeat attach must not close existing event");
    Expect(repeat_attach.module_remains_pinned, "repeat attach preserves pinned indicator");
    Expect(repeat_attach.next_phase == HookInitPhase::AttachFailed, "repeat attach sets AttachFailed");
    Expect(repeat_attach.failure_reason == AttachFailureReason::AlreadyAttempted, "reason is AlreadyAttempted");

    const auto ok = EvaluateProcessAttach(false, true, true, true);
    Expect(ok.allow_attach, "all prerequisites met must allow attach");
    Expect(!ok.should_close_shutdown_event, "successful attach keeps shutdown event open");
    Expect(ok.module_remains_pinned, "successful attach leaves module pinned");
    Expect(ok.next_phase == HookInitPhase::ThreadPending, "successful attach enters ThreadPending");
    Expect(ok.failure_reason == AttachFailureReason::None, "reason is None on success");
    Expect(!IsHookReady(ok.next_phase), "ThreadPending is not ready until runtime init succeeds");
}

void TestLifecycleSequences() {
    using cadence::init_policy::EvaluateProcessDetach;
    using cadence::init_policy::EvaluateRuntimeInit;
    using cadence::init_policy::HookInitPhase;
    using cadence::init_policy::IsHookReady;
    using cadence::init_policy::IsTerminalFailure;

    // Normal attach -> runtime success -> detach.
    const auto running = EvaluateRuntimeInit(HookInitPhase::ThreadPending, true);
    Expect(running == HookInitPhase::Running, "runtime success enters Running");
    Expect(IsHookReady(running), "Running is ready");
    Expect(!IsTerminalFailure(running), "Running is not terminal failure");
    const auto detached_after_run = EvaluateProcessDetach(running);
    Expect(detached_after_run == HookInitPhase::Detaching, "Running transitions to Detaching");

    // Failed attach -> detach must preserve AttachFailed.
    Expect(EvaluateProcessDetach(HookInitPhase::AttachFailed) == HookInitPhase::AttachFailed,
        "detach after AttachFailed must preserve AttachFailed");

    // Runtime failure -> detach must preserve RuntimeInitFailed.
    const auto runtime_failed = EvaluateRuntimeInit(HookInitPhase::ThreadPending, false);
    Expect(runtime_failed == HookInitPhase::RuntimeInitFailed, "runtime failure enters RuntimeInitFailed");
    Expect(IsTerminalFailure(runtime_failed), "RuntimeInitFailed is terminal");
    Expect(!IsHookReady(runtime_failed), "RuntimeInitFailed is not ready");
    Expect(EvaluateProcessDetach(runtime_failed) == HookInitPhase::RuntimeInitFailed,
        "detach after RuntimeInitFailed must preserve RuntimeInitFailed");

    // Detach during ThreadPending -> late worker init cannot overwrite Detaching.
    const auto detached_pending = EvaluateProcessDetach(HookInitPhase::ThreadPending);
    Expect(detached_pending == HookInitPhase::Detaching, "ThreadPending transitions to Detaching");
    Expect(EvaluateRuntimeInit(detached_pending, true) == HookInitPhase::Detaching,
        "Detaching stays Detaching on late init success");
    Expect(EvaluateRuntimeInit(detached_pending, false) == HookInitPhase::Detaching,
        "Detaching stays Detaching on late init failure");

    // Late worker init cannot overwrite terminal failures.
    Expect(EvaluateRuntimeInit(HookInitPhase::AttachFailed, true) == HookInitPhase::AttachFailed,
        "late init success cannot overwrite AttachFailed");
    Expect(EvaluateRuntimeInit(HookInitPhase::RuntimeInitFailed, true) == HookInitPhase::RuntimeInitFailed,
        "late init success cannot overwrite RuntimeInitFailed");
}

} // namespace

int main() {
    TestEvaluateProcessAttach();
    TestLifecycleSequences();

    if (g_failures == 0) {
        std::cout << "All hook_init_policy tests passed!\n";
        return 0;
    }
    return 1;
}
