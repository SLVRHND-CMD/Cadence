#pragma once

#include "consolemode/frame_pacer.h"
#include "consolemode/ipc_protocol.h"
#include "consolemode/overlay_state.h"

#include <windows.h>
#include <d3d12.h>
#include <dxgi1_4.h>

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#ifndef VK_USE_PLATFORM_WIN32_KHR
#define VK_USE_PLATFORM_WIN32_KHR
#endif
#include <vulkan/vulkan.h>

#include <cstdint>

namespace consolemode::overlay {

struct VulkanOverlayFrameContext {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical_device = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    VkQueue queue = VK_NULL_HANDLE;
    uint32_t queue_family_index = 0;
    uint32_t api_version = VK_API_VERSION_1_0;
    VkSwapchainKHR swapchain = VK_NULL_HANDLE;
    HWND hwnd = nullptr;
    VkFormat image_format = VK_FORMAT_B8G8R8A8_UNORM;
    VkExtent2D extent{};
    uint32_t min_image_count = 2;
    const VkImage* images = nullptr;
    uint32_t image_count = 0;
    uint32_t image_index = 0;
    const VkSemaphore* wait_semaphores = nullptr;
    uint32_t wait_semaphore_count = 0;
    PFN_vkGetInstanceProcAddr get_instance_proc_addr = nullptr;
    PFN_vkGetDeviceProcAddr get_device_proc_addr = nullptr;
};

bool ShouldBlockGameInput();
void OnBeforeResizeBuffers(IDXGISwapChain* swap_chain);
void OnDx12CommandQueueDestroying(void* queue_ptr);
void RenderFrame(
    IDXGISwapChain* swap_chain,
    ipc::GraphicsApi api,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed);

void OnOpenGLContextDeleting(HGLRC hglrc);
void RenderOpenGLFrame(
    HDC hdc,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed);

void OnVulkanSwapchainDestroying(VkDevice device, VkSwapchainKHR swapchain);
void OnVulkanDeviceDestroying(VkDevice device);
VkSemaphore RenderVulkanFrame(
    const VulkanOverlayFrameContext& ctx,
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed);

void Shutdown();

} // namespace consolemode::overlay
