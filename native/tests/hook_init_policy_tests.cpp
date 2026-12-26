#include "cadence/hook_init_policy.h"

#include <cstdlib>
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

    const auto no_event = EvaluateProcessAttach(false, false, false);
    Expect(!no_event.allow_attach, "missing shutdown event must deny attach");
    Expect(!no_event.should_close_shutdown_event, "missing shutdown event must not close handle");
    Expect(no_event.next_phase == HookInitPhase::AttachFailed, "missing shutdown event sets AttachFailed");
    Expect(no_event.failure_reason == AttachFailureReason::ShutdownEventFailed, "reason is ShutdownEventFailed");
    Expect(!IsHookReady(no_event.next_phase), "AttachFailed is not ready");

    const auto no_event_other_true = EvaluateProcessAttach(false, true, true);
    Expect(!no_event_other_true.allow_attach, "missing shutdown event denies attach even if flags true");
    Expect(no_event_other_true.failure_reason == AttachFailureReason::ShutdownEventFailed, "event failure takes precedence");

    const auto pin_failed = EvaluateProcessAttach(true, false, false);
    Expect(!pin_failed.allow_attach, "pin failure must deny attach");
    Expect(pin_failed.should_close_shutdown_event, "pin failure must close created shutdown event");
    Expect(pin_failed.next_phase == HookInitPhase::AttachFailed, "pin failure sets AttachFailed");
    Expect(pin_failed.failure_reason == AttachFailureReason::ModulePinFailed, "reason is ModulePinFailed");

    const auto thread_failed = EvaluateProcessAttach(true, true, false);
    Expect(!thread_failed.allow_attach, "CreateThread failure must deny attach");
    Expect(thread_failed.should_close_shutdown_event, "CreateThread failure must close shutdown event");
    Expect(thread_failed.next_phase == HookInitPhase::AttachFailed, "CreateThread failure sets AttachFailed");
    Expect(thread_failed.failure_reason == AttachFailureReason::InitThreadFailed, "reason is InitThreadFailed");
    Expect(!IsHookReady(thread_failed.next_phase), "CreateThread failure is not ready");

    const auto ok = EvaluateProcessAttach(true, true, true);
    Expect(ok.allow_attach, "all prerequisites met must allow attach");
    Expect(!ok.should_close_shutdown_event, "successful attach keeps shutdown event open");
    Expect(ok.next_phase == HookInitPhase::ThreadPending, "successful attach enters ThreadPending");
    Expect(ok.failure_reason == AttachFailureReason::None, "reason is None on success");
    Expect(!IsHookReady(ok.next_phase), "ThreadPending is not ready until runtime init succeeds");
}

void TestEvaluateRuntimeInit() {
    using cadence::init_policy::EvaluateRuntimeInit;
    using cadence::init_policy::HookInitPhase;
    using cadence::init_policy::IsHookReady;

    const auto running = EvaluateRuntimeInit(HookInitPhase::ThreadPending, true);
    Expect(running == HookInitPhase::Running, "runtime success enters Running");
    Expect(IsHookReady(running), "Running is ready");

    const auto failed = EvaluateRuntimeInit(HookInitPhase::ThreadPending, false);
    Expect(failed == HookInitPhase::RuntimeInitFailed, "runtime failure enters RuntimeInitFailed");
    Expect(!IsHookReady(failed), "RuntimeInitFailed is not ready");

    const auto detaching_true = EvaluateRuntimeInit(HookInitPhase::Detaching, true);
    Expect(detaching_true == HookInitPhase::Detaching, "Detaching stays Detaching on late init success");
    Expect(!IsHookReady(detaching_true), "Detaching is not ready");

    const auto detaching_false = EvaluateRuntimeInit(HookInitPhase::Detaching, false);
    Expect(detaching_false == HookInitPhase::Detaching, "Detaching stays Detaching on late init failure");
}

} // namespace

int main() {
    TestEvaluateProcessAttach();
    TestEvaluateRuntimeInit();

    if (g_failures == 0) {
        std::cout << "All hook_init_policy tests passed!\n";
        return 0;
    }
    return 1;
}
