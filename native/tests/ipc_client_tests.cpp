#include "cadence/ipc_client.h"

#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <iostream>
#include <thread>

namespace {

int g_failures = 0;

void Expect(bool cond, const char* msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++g_failures;
    }
}

void VerifyBinaryLayout() {
    using namespace cadence::ipc;
    static_assert(sizeof(IpcBlock) == 256, "IpcBlock must be exactly 256 bytes");
    static_assert(offsetof(IpcBlock, magic) == 0);
    static_assert(offsetof(IpcBlock, config_sequence) == 8);
    static_assert(offsetof(IpcBlock, target_pid) == 12);
    static_assert(offsetof(IpcBlock, target_fps_num) == 16);
    static_assert(offsetof(IpcBlock, target_fps_den) == 20);
    static_assert(offsetof(IpcBlock, pacing_mode) == 24);
    static_assert(offsetof(IpcBlock, flags) == 28);
    static_assert(offsetof(IpcBlock, hooked_pid) == 32);
    static_assert(offsetof(IpcBlock, heartbeat_ms) == 64);
    static_assert(offsetof(IpcBlock, overlay_command_sequence) == 72);
    static_assert(offsetof(IpcBlock, stability_status_code) == 140);
    static_assert(offsetof(IpcBlock, target_sync_interval) == 184);
    static_assert(offsetof(IpcBlock, scanout_judder_count) == 188);
    static_assert(offsetof(IpcBlock, scanout_jitter_us) == 192);
    static_assert(offsetof(IpcBlock, gpu_wait_time_us) == 196);
    static_assert(offsetof(IpcBlock, active_sync_interval) == 200);
    static_assert(offsetof(IpcBlock, overlay_chord_preset) == 204);
    static_assert(offsetof(IpcBlock, overlay_keyboard_hotkey) == 208);
    static_assert(offsetof(IpcBlock, stability_sequence) == 212);
    static_assert(offsetof(IpcBlock, gpu_exec_time_us) == 216);
    static_assert(offsetof(IpcBlock, gpu_exec_status) == 220);
    static_assert(offsetof(IpcBlock, present_diag_flags) == 224);
    static_assert(offsetof(IpcBlock, raw_sync_interval) == 228);
    static_assert(offsetof(IpcBlock, avg_scanout_interval_us) == 232);
    static_assert(offsetof(IpcBlock, reserved) == 236);
    static_assert(PresentDiagNone == 0u);
    static_assert(PresentDiagHasSample == (1u << 0));
    static_assert(PresentDiagSwapChainIntercepted == (1u << 1));
    static_assert(PresentDiagSwapChainAllowTearing == (1u << 2));
    static_assert(PresentDiagPresentAllowTearing == (1u << 3));
    static_assert(PresentDiagExclusiveFullscreen == (1u << 4));
    static_assert(PresentDiagWaitableSwapChainActive == (1u << 5));
    static_assert(PresentDiagScanoutHardwareStats == (1u << 6));
    static_assert(PresentDiagFlipUpgraded == (1u << 7));
    static_assert(kKnownPresentDiagFlagsMask == 0xFFu);
    static_assert(FlagGpuFencePacing == (1u << 3));
    static_assert(FlagVrrMode == (1u << 4));
    static_assert(FlagFrameGenAware == (1u << 7));
    static_assert(FlagPlayStationGlyphs == (1u << 8));
    static_assert(FlagEnableResourceInspector == (1u << 9));
    static_assert(FlagEnableGpuTimestamps == (1u << 10));
    static_assert(static_cast<uint32_t>(GpuExecStatusCode::DeviceRemoved) == 6u);
    static_assert(static_cast<uint32_t>(OverlayChordPreset::Default) == 0u);
    static_assert(static_cast<uint32_t>(OverlayChordPreset::BumperBack) == 1u);
    static_assert(static_cast<uint32_t>(OverlayChordPreset::BumperStart) == 2u);
    static_assert(static_cast<uint32_t>(OverlayChordPreset::TriggerBack) == 3u);
    static_assert(static_cast<uint32_t>(OverlayChordPreset::GuideConfirm) == 4u);
    static_assert(static_cast<uint32_t>(OverlayKeyboardHotkey::AltC) == 0u);
    static_assert(static_cast<uint32_t>(OverlayKeyboardHotkey::AltEnd) == 1u);
    static_assert(static_cast<uint32_t>(OverlayKeyboardHotkey::AltF8) == 2u);
    static_assert(static_cast<uint32_t>(StabilityVerdictCode::ScanoutCadenceDrift) == 7u);
}

cadence::ipc::IpcBlock MakeValidBlock() {
    cadence::ipc::IpcBlock block{};
    block.magic = cadence::ipc::kIpcMagic;
    block.version = cadence::ipc::kIpcVersion;
    return block;
}

void TestAttachValidation() {
    using namespace cadence;

    IpcClient client;
    Expect(!client.IsConnected(), "Starts disconnected");
    Expect(!client.AttachExternalBlock(nullptr, 1234), "Rejects null block");

    auto bad_magic = MakeValidBlock();
    bad_magic.magic = 0xDEADBEEFu;
    Expect(!client.AttachExternalBlock(&bad_magic, 1234), "Rejects bad magic");

    auto bad_ver = MakeValidBlock();
    bad_ver.version = 999u;
    Expect(!client.AttachExternalBlock(&bad_ver, 1234), "Rejects bad version");

    auto good = MakeValidBlock();
    Expect(client.AttachExternalBlock(&good, 4321, []() -> uint64_t { return 987654ULL; }), "Accepts valid block");
    Expect(client.IsConnected(), "IsConnected true after attach");

    client.Disconnect();
    Expect(!client.IsConnected(), "IsConnected false after disconnect");
}

void TestSeqlockAndPidFiltering() {
    using namespace cadence;

    auto block = MakeValidBlock();
    IpcClient client;
    Expect(client.AttachExternalBlock(&block, 5555), "Attached block");

    // Odd sequence means host write is in flight -> returns sequence 0
    block.config_sequence = 3;
    block.target_pid = 5555;
    block.target_fps_num = 60;
    auto odd_snap = client.ReadConfig();
    Expect(odd_snap.config_sequence == 0u, "Odd config_sequence rejected");
    Expect(!odd_snap.applies_to_this_process, "Odd snapshot does not apply");

    // Even sequence with matching PID and target_fps_den == 0 -> normalizes den to 1
    block.config_sequence = 4;
    block.target_fps_den = 0;
    block.pacing_mode = static_cast<uint32_t>(ipc::PacingMode::BusyWait);
    block.flags = ipc::FlagEnableOverlay | ipc::FlagVrrMode;
    block.target_sync_interval = 3;
    block.overlay_chord_preset = static_cast<uint32_t>(ipc::OverlayChordPreset::TriggerBack);
    block.overlay_keyboard_hotkey = static_cast<uint32_t>(ipc::OverlayKeyboardHotkey::AltF8);
    auto match_snap = client.ReadConfig();
    Expect(match_snap.config_sequence == 4u, "Even sequence read");
    Expect(match_snap.applies_to_this_process, "Matches target_pid == current_pid");
    Expect(match_snap.target_fps_num == 60u && match_snap.target_fps_den == 1u, "Normalizes target_fps_den 0 -> 1");
    Expect(match_snap.pacing_mode == ipc::PacingMode::BusyWait, "Reads pacing mode");
    Expect(match_snap.flags == (ipc::FlagEnableOverlay | ipc::FlagVrrMode), "Reads known flags");
    Expect(match_snap.target_sync_interval == 3u, "Reads target_sync_interval");
    Expect(match_snap.overlay_chord_preset == 3u, "Reads overlay_chord_preset");
    Expect(match_snap.overlay_keyboard_hotkey == 2u, "Reads overlay_keyboard_hotkey");

    // Broadcast target_pid == 0 applies
    block.target_pid = 0;
    block.config_sequence = 6;
    Expect(client.ReadConfig().applies_to_this_process, "target_pid == 0 applies to process");

    // Mismatched target_pid does not apply and skips stability snapshot
    block.target_pid = 9999;
    block.config_sequence = 8;
    block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::GpuBound);
    auto other_snap = client.ReadConfig();
    Expect(other_snap.config_sequence == 8u && !other_snap.applies_to_this_process, "Mismatched PID does not apply");
    Expect(other_snap.target_fps_num == 0u, "Mismatched PID leaves fps_num zero");
    Expect(client.ReadStabilitySnapshot().verdict == ipc::StabilityVerdictCode::Unknown,
           "Mismatched PID skips stability snapshot");
}

void TestSanitizationAndCulpritTermination() {
    using namespace cadence;

    auto block = MakeValidBlock();
    block.config_sequence = 2;
    block.target_pid = 100;
    block.target_fps_num = 40;
    block.target_fps_den = 1;
    block.pacing_mode = 99u;
    block.flags = ipc::FlagEnableOverlay | (1u << 29) | (1u << 31);
    block.overlay_chord_preset = 77u;
    block.overlay_keyboard_hotkey = 42u;
    block.stability_status_code = 123u;
    block.stability_flags = ipc::StabilityFlagCpuAffinityOptimized;
    block.stability_recommended_fps = 30;
    std::memset(block.stability_culprit, 'Z', sizeof(block.stability_culprit));

    IpcClient client;
    Expect(client.AttachExternalBlock(&block, 100), "Attached block for sanitization test");

    auto cfg = client.ReadConfig();
    Expect(cfg.pacing_mode == ipc::PacingMode::HybridWait, "Invalid pacing_mode falls back to HybridWait");
    Expect(cfg.flags == ipc::FlagEnableOverlay, "Unknown feature flag bits masked out");
    Expect(cfg.overlay_chord_preset == 0u, "Invalid chord preset falls back to Default (0)");
    Expect(cfg.overlay_keyboard_hotkey == 0u, "Invalid keyboard hotkey falls back to AltC (0)");

    auto stab = client.ReadStabilitySnapshot();
    Expect(stab.verdict == ipc::StabilityVerdictCode::Unknown, "Invalid stability verdict falls back to Unknown");
    Expect(stab.recommended_fps == 30u, "Preserves recommended_fps");
    Expect(stab.culprit[sizeof(stab.culprit) - 1] == '\0', "Unterminated culprit is null-terminated");
}

void TestHostHookMemoryOwnershipAndDisconnect() {
    using namespace cadence;

    auto block = MakeValidBlock();
    block.config_sequence = 10;
    block.target_pid = 777;
    block.target_fps_num = 40;
    block.target_fps_den = 1;
    block.pacing_mode = 1;
    block.flags = ipc::FlagEnableOverlay;
    block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::Stable);
    block.stability_flags = ipc::StabilityFlagProcessPriorityBoosted;
    block.stability_recommended_fps = 40;
    std::memset(block.stability_culprit, 'A', sizeof(block.stability_culprit));
    block.target_sync_interval = 3;
    block.overlay_chord_preset = 2;
    block.overlay_keyboard_hotkey = 1;
    for (size_t i = 0; i < sizeof(block.reserved); ++i) {
        block.reserved[i] = static_cast<uint8_t>(0xA5u ^ i);
    }

    const auto host_snapshot = block;

    IpcClient client;
    Expect(client.AttachExternalBlock(&block, 777, []() -> uint64_t { return 123456ULL; }), "Attached PID 777");

    PacerTelemetry tel{};
    tel.frame_count = 420;
    tel.last_frametime_us = 25000;
    tel.avg_fps_x100 = 4000;
    tel.last_work_time_us = 11000;
    tel.avg_work_time_us = 12000;
    tel.p99_frametime_us = 25500;
    tel.one_percent_low_x100 = 3920;
    tel.hitch_count = 1;
    tel.budget_overrun_count = 2;
    tel.headroom_percent_x10 = 520;
    tel.frametime_jitter_us = 300;
    tel.scanout_judder_count = 4;
    tel.scanout_jitter_us = 1500;
    tel.gpu_wait_time_us = 6000;
    tel.active_sync_interval = 3;
    tel.gpu_exec_time_us = 11500;
    tel.gpu_exec_status = static_cast<uint32_t>(ipc::GpuExecStatusCode::Available);
    tel.present_diag_flags = ipc::PresentDiagHasSample | ipc::PresentDiagSwapChainIntercepted | ipc::PresentDiagPresentAllowTearing;
    tel.raw_sync_interval = 1;
    tel.avg_scanout_interval_us = 25010;

    client.WriteTelemetry(ipc::GraphicsApi::DirectX12, tel, ipc::FlagEnableOverlay);
    Expect(block.hooked_pid == 777u, "Writes hooked_pid");
    Expect(block.graphics_api == static_cast<uint32_t>(ipc::GraphicsApi::DirectX12), "Writes graphics_api");
    Expect(block.frame_count == 420u && block.heartbeat_ms == 123456ULL, "Writes frame_count and deterministic heartbeat");
    Expect(block.gpu_exec_time_us == 11500u && block.gpu_exec_status == static_cast<uint32_t>(ipc::GpuExecStatusCode::Available),
           "Writes gpu_exec telemetry");
    Expect(block.present_diag_flags == tel.present_diag_flags &&
               block.raw_sync_interval == 1u &&
               block.avg_scanout_interval_us == 25010u,
           "Writes presentation diagnostic telemetry");

    client.WriteOverlayOverride(7, 30, 0, ipc::PacingMode::WaitableSwapChain, ipc::OverlayHudMode::Graph, true);
    Expect(block.overlay_command_sequence == 7u, "Writes overlay_command_sequence");
    Expect(block.overlay_target_fps_num == 30u && block.overlay_target_fps_den == 1u, "Normalizes overlay fps_den 0 -> 1");
    Expect(block.overlay_pacing_mode == 1u && block.overlay_hud_mode == 1u && block.overlay_visible == 1u,
           "Writes overlay override fields");

    // Verify all host-owned regions (0..31, 140..187, 204..215, 236..255) remain completely untouched
    const auto* orig_bytes = reinterpret_cast<const uint8_t*>(&host_snapshot);
    const auto* cur_bytes = reinterpret_cast<const uint8_t*>(&block);
    Expect(std::memcmp(orig_bytes, cur_bytes, 32) == 0, "Host bytes 0..31 untouched");
    Expect(std::memcmp(orig_bytes + 140, cur_bytes + 140, 48) == 0, "Host bytes 140..187 untouched");
    Expect(std::memcmp(orig_bytes + 204, cur_bytes + 204, 12) == 0, "Host bytes 204..215 untouched");
    Expect(std::memcmp(orig_bytes + 236, cur_bytes + 236, 20) == 0, "Reserved bytes 236..255 untouched");

    // Another client PID disconnecting must NOT clear PID 777's telemetry
    IpcClient other_client;
    Expect(other_client.AttachExternalBlock(&block, 888), "Attached PID 888");
    other_client.Disconnect();
    Expect(block.hooked_pid == 777u && block.avg_fps_x100 == 4000u, "Foreign PID disconnect leaves telemetry intact");

    // Owning client disconnecting clears hook telemetry without touching host-owned regions
    client.Disconnect();
    Expect(block.hooked_pid == 0u, "Owning disconnect clears hooked_pid");
    Expect(block.graphics_api == 0u && block.avg_fps_x100 == 0u && block.last_frametime_us == 0u,
           "Owning disconnect clears basic telemetry");
    Expect(block.scanout_judder_count == 0u && block.gpu_wait_time_us == 0u && block.active_sync_interval == 0u,
           "Owning disconnect clears extended telemetry");
    Expect(block.gpu_exec_time_us == 0u && block.gpu_exec_status == 0u,
           "Owning disconnect clears gpu_exec telemetry");
    Expect(block.present_diag_flags == 0u && block.raw_sync_interval == 0u && block.avg_scanout_interval_us == 0u,
           "Owning disconnect clears presentation diagnostic telemetry");
    Expect(std::memcmp(orig_bytes, cur_bytes, 32) == 0, "Host bytes 0..31 still untouched after disconnect");
    Expect(std::memcmp(orig_bytes + 140, cur_bytes + 140, 48) == 0, "Host bytes 140..187 still untouched after disconnect");
    Expect(std::memcmp(orig_bytes + 204, cur_bytes + 204, 12) == 0, "Host bytes 204..215 still untouched after disconnect");
    Expect(std::memcmp(orig_bytes + 236, cur_bytes + 236, 20) == 0, "Reserved bytes 236..255 still untouched after disconnect");
}

void TestConcurrentSeqlockNoTearing() {
    using namespace cadence;

    auto block = MakeValidBlock();
    block.target_pid = 42;
    block.config_sequence = 2;
    block.target_fps_num = 30;
    block.target_fps_den = 1;
    block.target_sync_interval = 4;

    std::atomic<bool> stop{false};
    std::atomic<int> consistent_reads{0};
    std::atomic<int> torn_reads{0};

    std::thread writer([&]() {
        std::atomic_ref<uint32_t> seq_ref(block.config_sequence);
        uint32_t seq = 2;
        for (int i = 0; i < 5000; ++i) {
            seq_ref.store(seq + 1, std::memory_order_release);
            if ((i & 1) == 0) {
                block.target_fps_num = 40;
                block.target_sync_interval = 3;
            } else {
                block.target_fps_num = 60;
                block.target_sync_interval = 2;
            }
            seq += 2;
            seq_ref.store(seq, std::memory_order_release);
        }
        stop.store(true, std::memory_order_release);
    });

    IpcClient reader;
    Expect(reader.AttachExternalBlock(&block, 42), "Reader attached for seqlock stress test");

    while (!stop.load(std::memory_order_acquire)) {
        auto snap = reader.ReadConfig();
        if (snap.config_sequence == 0) {
            continue;
        }
        const bool pair_ok =
            (snap.target_fps_num == 30 && snap.target_sync_interval == 4) ||
            (snap.target_fps_num == 40 && snap.target_sync_interval == 3) ||
            (snap.target_fps_num == 60 && snap.target_sync_interval == 2);
        if (pair_ok) {
            consistent_reads.fetch_add(1, std::memory_order_relaxed);
        } else {
            torn_reads.fetch_add(1, std::memory_order_relaxed);
        }
    }

    writer.join();
    Expect(torn_reads.load() == 0, "Seqlock produced zero torn reads");
    Expect(consistent_reads.load() > 0, "Seqlock observed consistent snapshots");
}

void TestReadStabilitySnapshotConsistencyAndTermination() {
    using namespace cadence;

    ipc::IpcBlock block{};
    block.magic = ipc::kIpcMagic;
    block.version = ipc::kIpcVersion;
    block.target_pid = 42;
    block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::GpuBound);
    block.stability_flags = 0x5Au;
    block.stability_recommended_fps = 40u;
    std::memset(block.stability_culprit, 'X', sizeof(block.stability_culprit));

    IpcClient client;
    Expect(client.AttachExternalBlock(&block, 42), "Attached for stability snapshot test");

    const auto snap = client.ReadStabilitySnapshot();
    Expect(snap.verdict == ipc::StabilityVerdictCode::GpuBound, "Stability verdict preserved");
    Expect(snap.stability_flags == 0x5Au, "Stability flags preserved");
    Expect(snap.recommended_fps == 40u, "Recommended FPS preserved");
    Expect(snap.culprit[sizeof(snap.culprit) - 1] == '\0', "Full-length culprit buffer is null-terminated");
    Expect(std::strlen(snap.culprit) == sizeof(snap.culprit) - 1, "Culprit truncated cleanly to 31 chars");

    // Odd stability_sequence means host write is in flight -> returns empty snapshot.
    block.stability_sequence = 3u;
    const auto odd_snap = client.ReadStabilitySnapshot();
    Expect(odd_snap.verdict == ipc::StabilityVerdictCode::Unknown && odd_snap.recommended_fps == 0u,
           "Odd stability_sequence rejected");
    // Seed a valid initial tuple matching the writer's domain before launching the concurrent writer.
    block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::GpuBound);
    block.stability_flags = 0x11u;
    block.stability_recommended_fps = 40u;
    std::memset(block.stability_culprit, 0, sizeof(block.stability_culprit));
    std::memcpy(block.stability_culprit, "gpu.exe", 7);
    block.stability_sequence = 4u;

    // Concurrent writer stress test verifying no torn (verdict, recommended_fps, culprit) tuples.
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> torn_reads{0};
    std::atomic<uint64_t> valid_reads{0};

    std::thread writer([&]() {
        std::atomic_ref<uint32_t> seq_ref(block.stability_sequence);
        uint32_t seq = 4u;
        for (uint32_t i = 0; i < 20000; ++i) {
            seq_ref.store(seq + 1u, std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_release);
            if ((i & 1u) == 0u) {
                block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::GpuBound);
                block.stability_flags = 0x11u;
                block.stability_recommended_fps = 40u;
                std::memset(block.stability_culprit, 0, sizeof(block.stability_culprit));
                std::memcpy(block.stability_culprit, "gpu.exe", 7);
            } else {
                block.stability_status_code = static_cast<uint32_t>(ipc::StabilityVerdictCode::CpuBound);
                block.stability_flags = 0x22u;
                block.stability_recommended_fps = 30u;
                std::memset(block.stability_culprit, 0, sizeof(block.stability_culprit));
                std::memcpy(block.stability_culprit, "cpu.exe", 7);
            }
            seq += 2u;
            seq_ref.store(seq, std::memory_order_release);
        }
        stop.store(true, std::memory_order_release);
    });

    while (!stop.load(std::memory_order_acquire)) {
        const auto s = client.ReadStabilitySnapshot();
        if (s.verdict == ipc::StabilityVerdictCode::Unknown && s.recommended_fps == 0u) {
            continue;
        }
        const bool is_gpu = s.verdict == ipc::StabilityVerdictCode::GpuBound &&
                            s.stability_flags == 0x11u &&
                            s.recommended_fps == 40u &&
                            std::strcmp(s.culprit, "gpu.exe") == 0;
        const bool is_cpu = s.verdict == ipc::StabilityVerdictCode::CpuBound &&
                            s.stability_flags == 0x22u &&
                            s.recommended_fps == 30u &&
                            std::strcmp(s.culprit, "cpu.exe") == 0;
        if (is_gpu || is_cpu) {
            valid_reads.fetch_add(1, std::memory_order_relaxed);
        } else {
            torn_reads.fetch_add(1, std::memory_order_relaxed);
        }
    }

    writer.join();
    Expect(torn_reads.load() == 0, "ReadStabilitySnapshot produced zero torn reads");
    Expect(valid_reads.load() > 0, "ReadStabilitySnapshot observed consistent snapshots");
}

} // namespace

int main() {
    VerifyBinaryLayout();
    TestAttachValidation();
    TestSeqlockAndPidFiltering();
    TestSanitizationAndCulpritTermination();
    TestHostHookMemoryOwnershipAndDisconnect();
    TestConcurrentSeqlockNoTearing();
    TestReadStabilitySnapshotConsistencyAndTermination();

    if (g_failures == 0) {
        std::cout << "All ipc_client tests passed!\n";
        return 0;
    }
    return 1;
}
