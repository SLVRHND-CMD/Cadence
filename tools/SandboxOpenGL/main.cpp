#ifdef _WIN32

#include "sandbox_common.h"

#include <windows.h>
#include <GL/gl.h>

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <string>
#include <utility>
#include <vector>

namespace {

constexpr wchar_t kWindowClassName[] = L"CadenceSandboxOpenGLWindowClass";
constexpr wchar_t kWindowTitle[] = L"Cadence Validation Sandbox (OpenGL)";
constexpr int kInitialWidth = 1280;
constexpr int kInitialHeight = 720;
constexpr int kResizeWidth = 960;
constexpr int kResizeHeight = 540;
constexpr double kTwoPi = 6.28318530717958647692;

struct WindowState {
    uint32_t width = static_cast<uint32_t>(kInitialWidth);
    uint32_t height = static_cast<uint32_t>(kInitialHeight);
    bool resize_pending = false;
    bool quit = false;
};

LRESULT CALLBACK WindowProc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    WindowState* state = nullptr;
    if (msg == WM_NCCREATE) {
        const auto* create_struct = reinterpret_cast<const CREATESTRUCTW*>(lparam);
        if (create_struct != nullptr) {
            state = static_cast<WindowState*>(create_struct->lpCreateParams);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(state));
        }
    } else {
        state = reinterpret_cast<WindowState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }

    switch (msg) {
        case WM_SIZE: {
            if (state != nullptr && wparam != SIZE_MINIMIZED) {
                const uint32_t new_w = static_cast<uint32_t>(LOWORD(lparam));
                const uint32_t new_h = static_cast<uint32_t>(HIWORD(lparam));
                if (new_w > 0u && new_h > 0u) {
                    state->width = new_w;
                    state->height = new_h;
                    state->resize_pending = true;
                }
            }
            return 0;
        }
        case WM_KEYDOWN: {
            if (wparam == VK_ESCAPE) {
                if (state != nullptr) {
                    state->quit = true;
                }
                PostQuitMessage(0);
                return 0;
            }
            break;
        }
        case WM_CLOSE: {
            if (state != nullptr) {
                state->quit = true;
            }
            DestroyWindow(hwnd);
            return 0;
        }
        case WM_DESTROY: {
            if (state != nullptr) {
                state->quit = true;
            }
            PostQuitMessage(0);
            return 0;
        }
        default:
            break;
    }

    return DefWindowProcW(hwnd, msg, wparam, lparam);
}

void ApplySwapInterval(uint32_t sync_interval) {
    PROC proc = wglGetProcAddress("wglSwapIntervalEXT");
    const auto addr = reinterpret_cast<std::uintptr_t>(proc);
    const std::uintptr_t invalid_sentinel = ~std::uintptr_t{0};
    if (addr != 0u &&
        addr != 1u &&
        addr != 2u &&
        addr != 3u &&
        addr != invalid_sentinel) {
        using WglSwapIntervalExtFn = BOOL(WINAPI*)(int);
        const auto wgl_swap_interval = reinterpret_cast<WglSwapIntervalExtFn>(proc);
        if (!wgl_swap_interval(static_cast<int>(sync_interval))) {
            std::fprintf(
                stderr,
                "Warning: wglSwapIntervalEXT(%u) returned FALSE.\n",
                sync_interval);
        }
    } else {
        std::fprintf(stderr, "Note: wglSwapIntervalEXT extension unavailable.\n");
    }
}

void DrawAnimatedFrame(double time_sec, uint32_t width, uint32_t height) {
    const float bg_r = static_cast<float>(0.08 + 0.05 * std::sin(time_sec * 0.7));
    const float bg_g = static_cast<float>(0.10 + 0.05 * std::sin(time_sec * 0.9 + 2.094));
    const float bg_b = static_cast<float>(0.16 + 0.06 * std::sin(time_sec * 1.1 + 4.188));

    glClearColor(bg_r, bg_g, bg_b, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);

    glMatrixMode(GL_PROJECTION);
    glLoadIdentity();
    glMatrixMode(GL_MODELVIEW);
    glLoadIdentity();

    const float aspect = (height > 0u)
        ? static_cast<float>(width) / static_cast<float>(height)
        : 1.0f;
    const float inv_aspect_x = (aspect > 1.0f) ? (1.0f / aspect) : 1.0f;
    const float inv_aspect_y = (aspect < 1.0f) ? aspect : 1.0f;

    const double base_angle = time_sec * 1.2;
    constexpr float kRadius = 0.65f;

    const double a0 = base_angle;
    const double a1 = base_angle + (kTwoPi / 3.0);
    const double a2 = base_angle + (2.0 * kTwoPi / 3.0);

    glBegin(GL_TRIANGLES);
    glColor3f(0.95f, 0.30f, 0.35f);
    glVertex2f(
        static_cast<float>(std::cos(a0)) * kRadius * inv_aspect_x,
        static_cast<float>(std::sin(a0)) * kRadius * inv_aspect_y);

    glColor3f(0.25f, 0.88f, 0.55f);
    glVertex2f(
        static_cast<float>(std::cos(a1)) * kRadius * inv_aspect_x,
        static_cast<float>(std::sin(a1)) * kRadius * inv_aspect_y);

    glColor3f(0.30f, 0.60f, 0.98f);
    glVertex2f(
        static_cast<float>(std::cos(a2)) * kRadius * inv_aspect_x,
        static_cast<float>(std::sin(a2)) * kRadius * inv_aspect_y);
    glEnd();
}

} // namespace

int main(int argc, char** argv) {
    const cadence::sandbox::SandboxCommonOptions opts =
        cadence::sandbox::ParseCommonOptions(argc, argv);
    const uint32_t sync_interval = opts.sync_interval_specified ? opts.sync_interval : 0u;

    cadence::sandbox::HookLoadResult hook_result;
    if (!opts.load_hook_path.empty()) {
        // opengl32.dll is already mapped via static import before main().
        hook_result = cadence::sandbox::LoadCadenceHookAndWait(opts.load_hook_path);
    }

    int exit_code = 0;
    std::string note;
    bool did_resize = false;
    uint64_t frame = 0u;
    std::vector<double> frame_times_ms;

    HINSTANCE hinstance = GetModuleHandleW(nullptr);
    HWND hwnd = nullptr;
    HDC hdc = nullptr;
    HGLRC hglrc = nullptr;
    bool class_registered = false;
    WindowState win_state;

    do {
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(WNDCLASSEXW);
        wc.style = CS_OWNDC | CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = &WindowProc;
        wc.hInstance = hinstance;
        wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)); // IDC_ARROW
        wc.lpszClassName = kWindowClassName;

        if (RegisterClassExW(&wc) == 0) {
            exit_code = 1;
            note = "RegisterClassExW failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }
        class_registered = true;

        RECT rect{0, 0, kInitialWidth, kInitialHeight};
        (void)AdjustWindowRect(&rect, WS_OVERLAPPEDWINDOW, FALSE);
        const int window_w = rect.right - rect.left;
        const int window_h = rect.bottom - rect.top;

        hwnd = CreateWindowExW(
            0u,
            kWindowClassName,
            kWindowTitle,
            WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            window_w,
            window_h,
            nullptr,
            nullptr,
            hinstance,
            &win_state);
        if (hwnd == nullptr) {
            exit_code = 1;
            note = "CreateWindowExW failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        hdc = GetDC(hwnd);
        if (hdc == nullptr) {
            exit_code = 1;
            note = "GetDC failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        PIXELFORMATDESCRIPTOR pfd{};
        pfd.nSize = sizeof(PIXELFORMATDESCRIPTOR);
        pfd.nVersion = 1u;
        pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
        pfd.iPixelType = PFD_TYPE_RGBA;
        pfd.cColorBits = 32u;
        pfd.cDepthBits = 24u;
        pfd.iLayerType = PFD_MAIN_PLANE;

        const int pixel_format = ChoosePixelFormat(hdc, &pfd);
        if (pixel_format == 0) {
            exit_code = 1;
            note = "ChoosePixelFormat failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        if (!SetPixelFormat(hdc, pixel_format, &pfd)) {
            exit_code = 1;
            note = "SetPixelFormat failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        hglrc = wglCreateContext(hdc);
        if (hglrc == nullptr) {
            exit_code = 1;
            note = "wglCreateContext failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        if (!wglMakeCurrent(hdc, hglrc)) {
            exit_code = 1;
            note = "wglMakeCurrent failed (err=" + std::to_string(GetLastError()) + ")";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        const GLubyte* gl_renderer = glGetString(GL_RENDERER);
        const GLubyte* gl_version = glGetString(GL_VERSION);
        if (gl_renderer != nullptr) {
            std::printf("GL_RENDERER: %s\n", reinterpret_cast<const char*>(gl_renderer));
        }
        if (gl_version != nullptr) {
            std::printf("GL_VERSION: %s\n", reinterpret_cast<const char*>(gl_version));
        }

        ApplySwapInterval(sync_interval);

        RECT client_rect{};
        if (GetClientRect(hwnd, &client_rect)) {
            const int cw = client_rect.right - client_rect.left;
            const int ch = client_rect.bottom - client_rect.top;
            if (cw > 0 && ch > 0) {
                win_state.width = static_cast<uint32_t>(cw);
                win_state.height = static_cast<uint32_t>(ch);
            }
        }
        win_state.resize_pending = false;
        glViewport(
            0,
            0,
            static_cast<GLsizei>(win_state.width),
            static_cast<GLsizei>(win_state.height));

        LARGE_INTEGER qpc_freq{};
        if (!QueryPerformanceFrequency(&qpc_freq) || qpc_freq.QuadPart <= 0) {
            exit_code = 1;
            note = "QueryPerformanceFrequency failed";
            std::fprintf(stderr, "%s\n", note.c_str());
            break;
        }

        if (opts.max_frames > 1u) {
            const uint64_t reserve_count = std::min<uint64_t>(opts.max_frames - 1u, 100000u);
            frame_times_ms.reserve(static_cast<size_t>(reserve_count));
        }

        LARGE_INTEGER start_qpc{};
        LARGE_INTEGER prev_qpc{};
        QueryPerformanceCounter(&start_qpc);
        prev_qpc = start_qpc;

        bool resize_triggered = false;

        while (!win_state.quit) {
            MSG msg{};
            while (PeekMessageW(&msg, nullptr, 0u, 0u, PM_REMOVE)) {
                if (msg.message == WM_QUIT) {
                    win_state.quit = true;
                    break;
                }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            if (win_state.quit) {
                break;
            }

            if (opts.resize_at_frame > 0u &&
                frame == opts.resize_at_frame &&
                !resize_triggered) {
                resize_triggered = true;
                cadence::sandbox::TriggerWindowResize(hwnd, kResizeWidth, kResizeHeight);
            }

            if (win_state.resize_pending) {
                win_state.resize_pending = false;
                glViewport(
                    0,
                    0,
                    static_cast<GLsizei>(win_state.width),
                    static_cast<GLsizei>(win_state.height));
                did_resize = true;
            }

            const double elapsed_sec =
                static_cast<double>(prev_qpc.QuadPart - start_qpc.QuadPart) /
                static_cast<double>(qpc_freq.QuadPart);
            DrawAnimatedFrame(elapsed_sec, win_state.width, win_state.height);

            (void)SwapBuffers(hdc);

            LARGE_INTEGER now_qpc{};
            QueryPerformanceCounter(&now_qpc);
            if (frame > 0u) {
                const double dt_ms =
                    static_cast<double>(now_qpc.QuadPart - prev_qpc.QuadPart) * 1000.0 /
                    static_cast<double>(qpc_freq.QuadPart);
                frame_times_ms.push_back(dt_ms);
            }
            prev_qpc = now_qpc;
            ++frame;

            if (opts.max_frames > 0u && frame >= opts.max_frames) {
                break;
            }
        }
    } while (false);

    if (hglrc != nullptr) {
        (void)wglMakeCurrent(nullptr, nullptr);
        (void)wglDeleteContext(hglrc);
        hglrc = nullptr;
    }
    if (hdc != nullptr && hwnd != nullptr) {
        (void)ReleaseDC(hwnd, hdc);
        hdc = nullptr;
    }
    if (hwnd != nullptr) {
        (void)DestroyWindow(hwnd);
        hwnd = nullptr;
    }
    if (class_registered) {
        (void)UnregisterClassW(kWindowClassName, hinstance);
    }

    const cadence::sandbox::FrameStatsSummary stats =
        cadence::sandbox::ComputeFrameStats(std::move(frame_times_ms), frame);

    std::printf(
        "frames=%llu median_frame_ms=%.3f p99_frame_ms=%.3f\n",
        static_cast<unsigned long long>(stats.frames),
        stats.median_ms,
        stats.p99_ms);

    if (!cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "OpenGL",
            stats,
            did_resize,
            hook_result,
            exit_code,
            note.c_str())) {
        std::fprintf(stderr, "Warning: failed to write metrics JSON.\n");
        if (exit_code == 0) {
            exit_code = 1;
        }
    }

    return exit_code;
}

#else

int main() {
    return 0;
}

#endif
