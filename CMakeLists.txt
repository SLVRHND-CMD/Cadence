cmake_minimum_required(VERSION 3.20)
project(ConsoleModeProNative LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(MSVC)
    # Link the CRT statically (/MT) so injected hook/driver DLLs never fail LoadLibraryW
    # when a target game ships an older local copy of MSVCP140.dll / VCRUNTIME140_1.dll.
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

# Platform-independent frame pacing, swapchain policy, overlay state, arbiter, IPC client, VRR controller & IPC protocol library
find_package(Threads REQUIRED)
add_library(consolemode_pacer STATIC
    native/ConsoleModePro.Hook/src/dx12_queue_registry.cpp
    native/ConsoleModePro.Hook/src/frame_pacer.cpp
    native/ConsoleModePro.Hook/src/ipc_client.cpp
    native/ConsoleModePro.Hook/src/swapchain_policy.cpp
    native/ConsoleModePro.Hook/src/overlay_state.cpp
    native/ConsoleModePro.Hook/src/present_arbiter.cpp
    native/ConsoleModePro.Drivers/src/vrr_controller.cpp
)
target_include_directories(consolemode_pacer PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Hook/include
    ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Drivers/include
)
target_link_libraries(consolemode_pacer PUBLIC Threads::Threads)
if(MSVC)
    target_compile_options(consolemode_pacer PRIVATE /W4 /sdl /guard:cf)
endif()

if(WIN32)
    include(FetchContent)
    set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)

    FetchContent_Declare(
        minhook
        GIT_REPOSITORY https://github.com/TsudaKageyu/minhook.git
        GIT_TAG c3fcafdc10146beb5919319d0683e44e3c30d537 # v1.3.4
    )
    FetchContent_Declare(
        imgui
        GIT_REPOSITORY https://github.com/ocornut/imgui.git
        GIT_TAG f5befd2d29e66809cd1110a152e375a7f1981f06 # v1.91.9b
    )
    FetchContent_Declare(
        vulkan_headers
        GIT_REPOSITORY https://github.com/KhronosGroup/Vulkan-Headers.git
        GIT_TAG 29f979ee5aa58b7b005f805ea8df7a855c39ff37 # v1.3.296
    )
    FetchContent_Declare(
        nvapi
        GIT_REPOSITORY https://github.com/NVIDIA/nvapi.git
        GIT_TAG 51e5aae4bc40c3ccd3fb7d4dfd94256e7bfc496e
    )
    FetchContent_Declare(
        adlx
        GIT_REPOSITORY https://github.com/GPUOpen-LibrariesAndSDKs/ADLX.git
        GIT_TAG 1ca2dd42f1df8cbd045489b7a20013a07692a446 # v2.0
    )
    FetchContent_MakeAvailable(minhook imgui vulkan_headers nvapi adlx)

    add_library(imgui_static STATIC
        ${imgui_SOURCE_DIR}/imgui.cpp
        ${imgui_SOURCE_DIR}/imgui_draw.cpp
        ${imgui_SOURCE_DIR}/imgui_tables.cpp
        ${imgui_SOURCE_DIR}/imgui_widgets.cpp
        ${imgui_SOURCE_DIR}/backends/imgui_impl_win32.cpp
        ${imgui_SOURCE_DIR}/backends/imgui_impl_dx11.cpp
        ${imgui_SOURCE_DIR}/backends/imgui_impl_dx12.cpp
        ${imgui_SOURCE_DIR}/backends/imgui_impl_opengl3.cpp
        ${imgui_SOURCE_DIR}/backends/imgui_impl_vulkan.cpp
    )
    target_include_directories(imgui_static PUBLIC
        ${imgui_SOURCE_DIR}
        ${imgui_SOURCE_DIR}/backends
        ${vulkan_headers_SOURCE_DIR}/include
    )
    target_compile_definitions(imgui_static PUBLIC
        IMGUI_IMPL_VULKAN_NO_PROTOTYPES
        VK_NO_PROTOTYPES
        VK_USE_PLATFORM_WIN32_KHR
        WIN32_LEAN_AND_MEAN
        NOMINMAX
    )
    target_link_libraries(imgui_static PRIVATE d3d11 d3d12 dxgi dwmapi d3dcompiler)

    add_library(adlx_helper STATIC
        ${adlx_SOURCE_DIR}/SDK/ADLXHelper/Windows/Cpp/ADLXHelper.cpp
        ${adlx_SOURCE_DIR}/SDK/Platform/Windows/WinAPIs.cpp
    )
    target_include_directories(adlx_helper PUBLIC
        ${adlx_SOURCE_DIR}
    )
    target_compile_definitions(adlx_helper PUBLIC
        UNICODE
        _UNICODE
    )

    add_library(ConsoleModeProHook SHARED
        native/ConsoleModePro.Hook/src/dllmain.cpp
        native/ConsoleModePro.Hook/src/hook_runtime.cpp
        native/ConsoleModePro.Hook/src/dxgi_hook.cpp
        native/ConsoleModePro.Hook/src/opengl_hook.cpp
        native/ConsoleModePro.Hook/src/vulkan_hook.cpp
        native/ConsoleModePro.Hook/src/xinput_hook.cpp
        native/ConsoleModePro.Hook/src/overlay_renderer.cpp
        native/ConsoleModePro.Hook/version.rc
    )
    set_target_properties(ConsoleModeProHook PROPERTIES
        OUTPUT_NAME "ConsoleModePro.Hook.x64"
        PREFIX ""
    )
    target_include_directories(ConsoleModeProHook PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Hook/include
        ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Hook/src
    )
    target_compile_definitions(ConsoleModeProHook PRIVATE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        UNICODE
        _UNICODE
    )
    target_link_libraries(ConsoleModeProHook PRIVATE
        consolemode_pacer
        minhook
        imgui_static
        dxgi
        d3d11
        d3d12
        d3dcompiler
        dwmapi
        winmm
        user32
    )
    if(MSVC)
        target_compile_options(ConsoleModeProHook PRIVATE /W4 /sdl /guard:cf)
        target_link_options(ConsoleModeProHook PRIVATE /GUARD:CF)
    endif()

    add_library(ConsoleModeProDrivers SHARED
        native/ConsoleModePro.Drivers/src/nvapi_vrr_backend.cpp
        native/ConsoleModePro.Drivers/src/adlx_vrr_backend.cpp
        native/ConsoleModePro.Drivers/src/drivers_exports.cpp
        native/ConsoleModePro.Drivers/version.rc
    )
    set_target_properties(ConsoleModeProDrivers PROPERTIES
        OUTPUT_NAME "ConsoleModePro.Drivers.x64"
        PREFIX ""
    )
    target_include_directories(ConsoleModeProDrivers PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Drivers/include
        ${CMAKE_CURRENT_SOURCE_DIR}/native/ConsoleModePro.Drivers/src
        ${nvapi_SOURCE_DIR}
        ${adlx_SOURCE_DIR}
    )
    target_compile_definitions(ConsoleModeProDrivers PRIVATE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        UNICODE
        _UNICODE
    )
    target_link_libraries(ConsoleModeProDrivers PRIVATE
        consolemode_pacer
        adlx_helper
        ${nvapi_SOURCE_DIR}/amd64/nvapi64.lib
        user32
    )
    if(MSVC)
        target_compile_options(ConsoleModeProDrivers PRIVATE /W4 /sdl /guard:cf)
        target_link_options(ConsoleModeProDrivers PRIVATE /GUARD:CF)
    endif()
endif()

include(CTest)
if(BUILD_TESTING)
    foreach(test_name
        frame_pacer_tests
        swapchain_policy_tests
        present_arbiter_tests
        dx12_queue_registry_tests
        ipc_client_tests
    )
        add_executable(${test_name}
            native/tests/${test_name}.cpp
        )
        target_link_libraries(${test_name} PRIVATE consolemode_pacer)
        add_test(NAME ${test_name} COMMAND ${test_name})
    endforeach()
endif()
