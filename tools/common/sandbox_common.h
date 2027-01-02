#pragma once

#ifdef _WIN32

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace cadence::sandbox {

struct SandboxCommonOptions {
    uint64_t max_frames = 0u;
    uint64_t resize_at_frame = 0u;
    uint32_t sync_interval = 0u;
    bool sync_interval_specified = false;
    bool enable_debug = false;
    std::string load_hook_path;
    std::string metrics_json_path;
    std::string export_rri_path;
};

struct HookLoadResult {
    bool requested = false;
    bool loaded = false;
    uint32_t init_phase = 0u;
};

struct FrameStatsSummary {
    uint64_t frames = 0u;
    double median_ms = 0.0;
    double p95_ms = 0.0;
    double p99_ms = 0.0;
    double avg_fps = 0.0;
};

inline SandboxCommonOptions ParseCommonOptions(int argc, char** argv) {
    SandboxCommonOptions opts;
    for (int i = 1; i < argc; ++i) {
        if (std::strcmp(argv[i], "--frames") == 0 && i + 1 < argc) {
            opts.max_frames = std::strtoull(argv[++i], nullptr, 10);
        } else if (std::strcmp(argv[i], "--resize-at") == 0 && i + 1 < argc) {
            opts.resize_at_frame = std::strtoull(argv[++i], nullptr, 10);
        } else if (std::strcmp(argv[i], "--sync-interval") == 0 && i + 1 < argc) {
            const unsigned long long val = std::strtoull(argv[++i], nullptr, 10);
            opts.sync_interval = (val > 0ull) ? 1u : 0u;
            opts.sync_interval_specified = true;
        } else if (std::strcmp(argv[i], "--debug") == 0) {
            opts.enable_debug = true;
        } else if (std::strcmp(argv[i], "--load-hook") == 0 && i + 1 < argc) {
            opts.load_hook_path = argv[++i];
        } else if (std::strcmp(argv[i], "--metrics-json") == 0 && i + 1 < argc) {
            opts.metrics_json_path = argv[++i];
        } else if (std::strcmp(argv[i], "--export-rri") == 0 && i + 1 < argc) {
            opts.export_rri_path = argv[++i];
        }
    }
    return opts;
}

inline std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) {
        return {};
    }
    const int required = MultiByteToWideChar(
        CP_UTF8,
        0,
        utf8.data(),
        static_cast<int>(utf8.size()),
        nullptr,
        0);
    if (required <= 0) {
        return {};
    }
    std::wstring wide(static_cast<size_t>(required), L'\0');
    const int written = MultiByteToWideChar(
        CP_UTF8,
        0,
        utf8.data(),
        static_cast<int>(utf8.size()),
        wide.data(),
        required);
    if (written <= 0) {
        return {};
    }
    return wide;
}

inline HookLoadResult LoadCadenceHookAndWait(const std::string& hook_path, uint32_t timeout_ms = 3000u) {
    HookLoadResult result;
    if (hook_path.empty()) {
        return result;
    }
    result.requested = true;

    const std::wstring wide_path = Utf8ToWide(hook_path);
    if (wide_path.empty()) {
        std::fprintf(stderr, "Failed to convert hook path to wide string.\n");
        return result;
    }

    HMODULE hook_module = LoadLibraryW(wide_path.c_str());
    if (hook_module == nullptr) {
        std::fprintf(stderr, "LoadLibraryW failed for hook '%s' (err=%lu).\n",
            hook_path.c_str(),
            static_cast<unsigned long>(GetLastError()));
        return result;
    }
    result.loaded = true;

    using GetInitPhaseFn = uint32_t(__cdecl*)();
    auto get_phase = reinterpret_cast<GetInitPhaseFn>(
        GetProcAddress(hook_module, "cadence_hook_get_init_phase"));
    if (get_phase == nullptr) {
        std::fprintf(stderr, "Warning: cadence_hook_get_init_phase export missing; waiting 400 ms.\n");
        Sleep(400u);
        return result;
    }

    constexpr uint32_t kPollMs = 25u;
    uint32_t elapsed_ms = 0u;
    for (;;) {
        const uint32_t phase = get_phase();
        result.init_phase = phase;
        // HookInitPhase: 1=AttachFailed, 3=RuntimeInitFailed, 4=Running
        if (phase == 4u) {
            // Give HookInitThread time to finish DXGI/OpenGL/Vulkan hook installation
            // before the sandbox creates its swapchain or graphics instance.
            Sleep(350u);
            break;
        }
        if (phase == 1u || phase == 3u) {
            std::fprintf(stderr, "Cadence hook reported terminal init failure phase=%u.\n", phase);
            break;
        }
        if (elapsed_ms >= timeout_ms) {
            std::fprintf(stderr, "Timed out waiting for Cadence hook init (last phase=%u).\n", phase);
            break;
        }
        Sleep(kPollMs);
        elapsed_ms += kPollMs;
    }

    return result;
}

inline FrameStatsSummary ComputeFrameStats(std::vector<double> frame_times_ms, uint64_t total_frames) {
    FrameStatsSummary stats;
    stats.frames = total_frames;
    if (frame_times_ms.empty()) {
        return stats;
    }

    double sum_ms = 0.0;
    for (double dt : frame_times_ms) {
        sum_ms += dt;
    }
    if (sum_ms > 0.0) {
        const double mean_ms = sum_ms / static_cast<double>(frame_times_ms.size());
        if (mean_ms > 0.0) {
            stats.avg_fps = 1000.0 / mean_ms;
        }
    }

    std::sort(frame_times_ms.begin(), frame_times_ms.end());
    const size_t n = frame_times_ms.size();
    const size_t mid = n / 2u;
    stats.median_ms = (n % 2u == 0u)
        ? (frame_times_ms[mid - 1u] + frame_times_ms[mid]) * 0.5
        : frame_times_ms[mid];

    const auto percentile = [&frame_times_ms, n](double p) -> double {
        const size_t idx = std::min(
            n - 1u,
            static_cast<size_t>(p * static_cast<double>(n - 1u) + 0.5));
        return frame_times_ms[idx];
    };
    stats.p95_ms = percentile(0.95);
    stats.p99_ms = percentile(0.99);
    return stats;
}

inline std::string EscapeJsonString(const std::string& input) {
    std::string out;
    out.reserve(input.size() + 8u);
    for (unsigned char c : input) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20u) {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned int>(c));
                    out += buf;
                } else {
                    out.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    return out;
}

inline bool WriteMetricsJson(
    const std::string& path,
    const char* api_name,
    const FrameStatsSummary& stats,
    bool resized,
    const HookLoadResult& hook,
    int exit_code,
    const char* note = "") {
    if (path.empty()) {
        return true;
    }

    const std::string safe_api = EscapeJsonString(api_name != nullptr ? api_name : "");
    const std::string safe_note = EscapeJsonString(note != nullptr ? note : "");

    char buf[1024];
    const int written = std::snprintf(
        buf,
        sizeof(buf),
        "{\n"
        "  \"api\": \"%s\",\n"
        "  \"exitCode\": %d,\n"
        "  \"frames\": %llu,\n"
        "  \"medianFrameMs\": %.3f,\n"
        "  \"p95FrameMs\": %.3f,\n"
        "  \"p99FrameMs\": %.3f,\n"
        "  \"avgFps\": %.2f,\n"
        "  \"resized\": %s,\n"
        "  \"hookRequested\": %s,\n"
        "  \"hookLoaded\": %s,\n"
        "  \"hookInitPhase\": %u,\n"
        "  \"note\": \"%s\"\n"
        "}\n",
        safe_api.c_str(),
        exit_code,
        static_cast<unsigned long long>(stats.frames),
        stats.median_ms,
        stats.p95_ms,
        stats.p99_ms,
        stats.avg_fps,
        resized ? "true" : "false",
        hook.requested ? "true" : "false",
        hook.loaded ? "true" : "false",
        hook.init_phase,
        safe_note.c_str());
    if (written <= 0) {
        return false;
    }

    std::ofstream out(path, std::ios::out | std::ios::binary | std::ios::trunc);
    if (!out.is_open()) {
        std::fprintf(stderr, "Failed to open metrics JSON path '%s'.\n", path.c_str());
        return false;
    }

    const size_t len = std::min(static_cast<size_t>(written), sizeof(buf) - 1u);
    out.write(buf, static_cast<std::streamsize>(len));
    out.close();
    return static_cast<bool>(out);
}

inline void TriggerWindowResize(HWND hwnd, int width = 960, int height = 540) {
    if (hwnd == nullptr) {
        return;
    }
    SetWindowPos(
        hwnd,
        nullptr,
        0,
        0,
        width,
        height,
        SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
}

} // namespace cadence::sandbox

#endif // _WIN32
