#ifdef _WIN32

#include "sandbox_common.h"

#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#ifndef VK_USE_PLATFORM_WIN32_KHR
#define VK_USE_PLATFORM_WIN32_KHR
#endif
#include <vulkan/vulkan.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

namespace {

constexpr wchar_t kWindowClassName[] = L"CadenceSandboxVulkanClass";
constexpr wchar_t kWindowTitle[] = L"Cadence Validation Sandbox (Vulkan)";
constexpr int kInitialClientWidth = 1280;
constexpr int kInitialClientHeight = 720;
constexpr int kResizeWidth = 960;
constexpr int kResizeHeight = 540;
constexpr int kExitCodeSkipped = 77;
constexpr int kExitCodeError = 1;

struct WindowState {
    bool quit_requested = false;
    bool resize_pending = false;
    uint32_t width = static_cast<uint32_t>(kInitialClientWidth);
    uint32_t height = static_cast<uint32_t>(kInitialClientHeight);
};

struct AppState {
    cadence::sandbox::HookLoadResult hook_result{};
    HMODULE vulkan_module = nullptr;
    HINSTANCE hinstance = nullptr;
    HWND hwnd = nullptr;
    bool window_class_registered = false;

    // Loader & instance entry points
    PFN_vkGetInstanceProcAddr vkGetInstanceProcAddr = nullptr;
    PFN_vkEnumerateInstanceExtensionProperties vkEnumerateInstanceExtensionProperties = nullptr;
    PFN_vkCreateInstance vkCreateInstance = nullptr;
    PFN_vkDestroyInstance vkDestroyInstance = nullptr;
    PFN_vkEnumeratePhysicalDevices vkEnumeratePhysicalDevices = nullptr;
    PFN_vkEnumerateDeviceExtensionProperties vkEnumerateDeviceExtensionProperties = nullptr;
    PFN_vkGetPhysicalDeviceQueueFamilyProperties vkGetPhysicalDeviceQueueFamilyProperties = nullptr;
    PFN_vkCreateWin32SurfaceKHR vkCreateWin32SurfaceKHR = nullptr;
    PFN_vkDestroySurfaceKHR vkDestroySurfaceKHR = nullptr;
    PFN_vkGetPhysicalDeviceSurfaceSupportKHR vkGetPhysicalDeviceSurfaceSupportKHR = nullptr;
    PFN_vkGetPhysicalDeviceSurfaceCapabilitiesKHR vkGetPhysicalDeviceSurfaceCapabilitiesKHR = nullptr;
    PFN_vkGetPhysicalDeviceSurfaceFormatsKHR vkGetPhysicalDeviceSurfaceFormatsKHR = nullptr;
    PFN_vkGetPhysicalDeviceSurfacePresentModesKHR vkGetPhysicalDeviceSurfacePresentModesKHR = nullptr;
    PFN_vkCreateDevice vkCreateDevice = nullptr;
    PFN_vkGetDeviceProcAddr vkGetDeviceProcAddr = nullptr;

    // Device entry points
    PFN_vkDestroyDevice vkDestroyDevice = nullptr;
    PFN_vkGetDeviceQueue vkGetDeviceQueue = nullptr;
    PFN_vkDeviceWaitIdle vkDeviceWaitIdle = nullptr;
    PFN_vkCreateSwapchainKHR vkCreateSwapchainKHR = nullptr;
    PFN_vkDestroySwapchainKHR vkDestroySwapchainKHR = nullptr;
    PFN_vkGetSwapchainImagesKHR vkGetSwapchainImagesKHR = nullptr;
    PFN_vkAcquireNextImageKHR vkAcquireNextImageKHR = nullptr;
    PFN_vkQueuePresentKHR vkQueuePresentKHR = nullptr;
    PFN_vkCreateImageView vkCreateImageView = nullptr;
    PFN_vkDestroyImageView vkDestroyImageView = nullptr;
    PFN_vkCreateRenderPass vkCreateRenderPass = nullptr;
    PFN_vkDestroyRenderPass vkDestroyRenderPass = nullptr;
    PFN_vkCreateFramebuffer vkCreateFramebuffer = nullptr;
    PFN_vkDestroyFramebuffer vkDestroyFramebuffer = nullptr;
    PFN_vkCreateCommandPool vkCreateCommandPool = nullptr;
    PFN_vkDestroyCommandPool vkDestroyCommandPool = nullptr;
    PFN_vkAllocateCommandBuffers vkAllocateCommandBuffers = nullptr;
    PFN_vkResetCommandBuffer vkResetCommandBuffer = nullptr;
    PFN_vkBeginCommandBuffer vkBeginCommandBuffer = nullptr;
    PFN_vkEndCommandBuffer vkEndCommandBuffer = nullptr;
    PFN_vkCmdBeginRenderPass vkCmdBeginRenderPass = nullptr;
    PFN_vkCmdEndRenderPass vkCmdEndRenderPass = nullptr;
    PFN_vkCreateSemaphore vkCreateSemaphore = nullptr;
    PFN_vkDestroySemaphore vkDestroySemaphore = nullptr;
    PFN_vkCreateFence vkCreateFence = nullptr;
    PFN_vkDestroyFence vkDestroyFence = nullptr;
    PFN_vkWaitForFences vkWaitForFences = nullptr;
    PFN_vkResetFences vkResetFences = nullptr;
    PFN_vkQueueSubmit vkQueueSubmit = nullptr;

    // Vulkan handles
    VkInstance instance = VK_NULL_HANDLE;
    VkSurfaceKHR surface = VK_NULL_HANDLE;
    VkPhysicalDevice physical_device = VK_NULL_HANDLE;
    uint32_t queue_family_index = 0u;
    VkDevice device = VK_NULL_HANDLE;
    VkQueue queue = VK_NULL_HANDLE;

    VkSwapchainKHR swapchain = VK_NULL_HANDLE;
    VkFormat swapchain_format = VK_FORMAT_UNDEFINED;
    VkExtent2D swapchain_extent{};
    VkRenderPass render_pass = VK_NULL_HANDLE;
    std::vector<VkImage> swapchain_images;
    std::vector<VkImageView> swapchain_image_views;
    std::vector<VkFramebuffer> framebuffers;

    VkCommandPool command_pool = VK_NULL_HANDLE;
    VkCommandBuffer command_buffer = VK_NULL_HANDLE;
    VkSemaphore image_available_semaphore = VK_NULL_HANDLE;
    VkSemaphore render_finished_semaphore = VK_NULL_HANDLE;
    VkFence in_flight_fence = VK_NULL_HANDLE;
};

enum class SwapchainBuildResult {
    Ok,
    Minimized,
    Failed
};

template <typename Fn>
bool LoadInstanceProc(PFN_vkGetInstanceProcAddr getter, VkInstance instance, const char* name, Fn& out_fn) {
    out_fn = reinterpret_cast<Fn>(getter(instance, name));
    if (out_fn == nullptr) {
        std::printf("Missing Vulkan instance function: %s\n", name);
        return false;
    }
    return true;
}

template <typename Fn>
bool LoadDeviceProc(PFN_vkGetDeviceProcAddr getter, VkDevice device, const char* name, Fn& out_fn) {
    out_fn = reinterpret_cast<Fn>(getter(device, name));
    if (out_fn == nullptr) {
        std::printf("Missing Vulkan device function: %s\n", name);
        return false;
    }
    return true;
}

LRESULT CALLBACK WindowProc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    auto* state = reinterpret_cast<WindowState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    switch (msg) {
        case WM_NCCREATE: {
            const auto* create_struct = reinterpret_cast<const CREATESTRUCTW*>(lparam);
            SetWindowLongPtrW(
                hwnd,
                GWLP_USERDATA,
                reinterpret_cast<LONG_PTR>(create_struct->lpCreateParams));
            return TRUE;
        }
        case WM_SIZE:
            if (state != nullptr) {
                const uint32_t w = static_cast<uint32_t>(LOWORD(lparam));
                const uint32_t h = static_cast<uint32_t>(HIWORD(lparam));
                state->width = w;
                state->height = h;
                if (w > 0u && h > 0u) {
                    state->resize_pending = true;
                }
            }
            return 0;
        case WM_CLOSE:
            if (state != nullptr) {
                state->quit_requested = true;
            }
            return 0;
        case WM_DESTROY:
            if (state != nullptr) {
                state->quit_requested = true;
            }
            PostQuitMessage(0);
            return 0;
        default:
            return DefWindowProcW(hwnd, msg, wparam, lparam);
    }
}

void DestroySwapchainDependents(AppState& app) {
    if (app.device == VK_NULL_HANDLE) {
        return;
    }
    if (app.vkDestroyFramebuffer != nullptr) {
        for (VkFramebuffer fb : app.framebuffers) {
            if (fb != VK_NULL_HANDLE) {
                app.vkDestroyFramebuffer(app.device, fb, nullptr);
            }
        }
    }
    app.framebuffers.clear();

    if (app.vkDestroyImageView != nullptr) {
        for (VkImageView view : app.swapchain_image_views) {
            if (view != VK_NULL_HANDLE) {
                app.vkDestroyImageView(app.device, view, nullptr);
            }
        }
    }
    app.swapchain_image_views.clear();
    app.swapchain_images.clear();

    if (app.render_pass != VK_NULL_HANDLE && app.vkDestroyRenderPass != nullptr) {
        app.vkDestroyRenderPass(app.device, app.render_pass, nullptr);
        app.render_pass = VK_NULL_HANDLE;
    }
}

void CleanupApp(AppState& app) {
    if (app.device != VK_NULL_HANDLE && app.vkDeviceWaitIdle != nullptr) {
        (void)app.vkDeviceWaitIdle(app.device);
    }

    if (app.device != VK_NULL_HANDLE) {
        if (app.in_flight_fence != VK_NULL_HANDLE && app.vkDestroyFence != nullptr) {
            app.vkDestroyFence(app.device, app.in_flight_fence, nullptr);
            app.in_flight_fence = VK_NULL_HANDLE;
        }
        if (app.render_finished_semaphore != VK_NULL_HANDLE && app.vkDestroySemaphore != nullptr) {
            app.vkDestroySemaphore(app.device, app.render_finished_semaphore, nullptr);
            app.render_finished_semaphore = VK_NULL_HANDLE;
        }
        if (app.image_available_semaphore != VK_NULL_HANDLE && app.vkDestroySemaphore != nullptr) {
            app.vkDestroySemaphore(app.device, app.image_available_semaphore, nullptr);
            app.image_available_semaphore = VK_NULL_HANDLE;
        }
        if (app.command_pool != VK_NULL_HANDLE && app.vkDestroyCommandPool != nullptr) {
            app.vkDestroyCommandPool(app.device, app.command_pool, nullptr);
            app.command_pool = VK_NULL_HANDLE;
            app.command_buffer = VK_NULL_HANDLE;
        }

        DestroySwapchainDependents(app);

        if (app.swapchain != VK_NULL_HANDLE && app.vkDestroySwapchainKHR != nullptr) {
            app.vkDestroySwapchainKHR(app.device, app.swapchain, nullptr);
            app.swapchain = VK_NULL_HANDLE;
        }
        if (app.vkDestroyDevice != nullptr) {
            app.vkDestroyDevice(app.device, nullptr);
        }
        app.device = VK_NULL_HANDLE;
        app.queue = VK_NULL_HANDLE;
    }

    if (app.surface != VK_NULL_HANDLE && app.instance != VK_NULL_HANDLE && app.vkDestroySurfaceKHR != nullptr) {
        app.vkDestroySurfaceKHR(app.instance, app.surface, nullptr);
        app.surface = VK_NULL_HANDLE;
    }

    if (app.instance != VK_NULL_HANDLE && app.vkDestroyInstance != nullptr) {
        app.vkDestroyInstance(app.instance, nullptr);
        app.instance = VK_NULL_HANDLE;
    }

    if (app.hwnd != nullptr) {
        DestroyWindow(app.hwnd);
        app.hwnd = nullptr;
    }

    if (app.window_class_registered && app.hinstance != nullptr) {
        UnregisterClassW(kWindowClassName, app.hinstance);
        app.window_class_registered = false;
    }

    // Never unload vulkan-1.dll if Cadence.Hook was loaded, so hooked detours remain valid.
    if (app.vulkan_module != nullptr && !app.hook_result.loaded) {
        FreeLibrary(app.vulkan_module);
        app.vulkan_module = nullptr;
    }
}

bool HasRequiredInstanceExtensions(const AppState& app) {
    uint32_t ext_count = 0u;
    VkResult res = app.vkEnumerateInstanceExtensionProperties(nullptr, &ext_count, nullptr);
    if (res != VK_SUCCESS || ext_count == 0u) {
        return false;
    }

    std::vector<VkExtensionProperties> extensions(ext_count);
    res = app.vkEnumerateInstanceExtensionProperties(nullptr, &ext_count, extensions.data());
    if (res != VK_SUCCESS && res != VK_INCOMPLETE) {
        return false;
    }
    extensions.resize(ext_count);

    bool has_surface = false;
    bool has_win32_surface = false;
    for (const VkExtensionProperties& ext : extensions) {
        if (std::strcmp(ext.extensionName, VK_KHR_SURFACE_EXTENSION_NAME) == 0) {
            has_surface = true;
        } else if (std::strcmp(ext.extensionName, VK_KHR_WIN32_SURFACE_EXTENSION_NAME) == 0) {
            has_win32_surface = true;
        }
    }
    return has_surface && has_win32_surface;
}

bool LoadInstanceFunctions(AppState& app) {
    return LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkDestroyInstance", app.vkDestroyInstance) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkEnumeratePhysicalDevices", app.vkEnumeratePhysicalDevices) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkEnumerateDeviceExtensionProperties", app.vkEnumerateDeviceExtensionProperties) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetPhysicalDeviceQueueFamilyProperties", app.vkGetPhysicalDeviceQueueFamilyProperties) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkCreateWin32SurfaceKHR", app.vkCreateWin32SurfaceKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkDestroySurfaceKHR", app.vkDestroySurfaceKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetPhysicalDeviceSurfaceSupportKHR", app.vkGetPhysicalDeviceSurfaceSupportKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetPhysicalDeviceSurfaceCapabilitiesKHR", app.vkGetPhysicalDeviceSurfaceCapabilitiesKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetPhysicalDeviceSurfaceFormatsKHR", app.vkGetPhysicalDeviceSurfaceFormatsKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetPhysicalDeviceSurfacePresentModesKHR", app.vkGetPhysicalDeviceSurfacePresentModesKHR) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkCreateDevice", app.vkCreateDevice) &&
           LoadInstanceProc(app.vkGetInstanceProcAddr, app.instance, "vkGetDeviceProcAddr", app.vkGetDeviceProcAddr);
}

bool LoadDeviceFunctions(AppState& app) {
    return LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyDevice", app.vkDestroyDevice) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkGetDeviceQueue", app.vkGetDeviceQueue) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDeviceWaitIdle", app.vkDeviceWaitIdle) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateSwapchainKHR", app.vkCreateSwapchainKHR) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroySwapchainKHR", app.vkDestroySwapchainKHR) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkGetSwapchainImagesKHR", app.vkGetSwapchainImagesKHR) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkAcquireNextImageKHR", app.vkAcquireNextImageKHR) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkQueuePresentKHR", app.vkQueuePresentKHR) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateImageView", app.vkCreateImageView) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyImageView", app.vkDestroyImageView) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateRenderPass", app.vkCreateRenderPass) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyRenderPass", app.vkDestroyRenderPass) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateFramebuffer", app.vkCreateFramebuffer) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyFramebuffer", app.vkDestroyFramebuffer) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateCommandPool", app.vkCreateCommandPool) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyCommandPool", app.vkDestroyCommandPool) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkAllocateCommandBuffers", app.vkAllocateCommandBuffers) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkResetCommandBuffer", app.vkResetCommandBuffer) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkBeginCommandBuffer", app.vkBeginCommandBuffer) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkEndCommandBuffer", app.vkEndCommandBuffer) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCmdBeginRenderPass", app.vkCmdBeginRenderPass) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCmdEndRenderPass", app.vkCmdEndRenderPass) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateSemaphore", app.vkCreateSemaphore) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroySemaphore", app.vkDestroySemaphore) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkCreateFence", app.vkCreateFence) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkDestroyFence", app.vkDestroyFence) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkWaitForFences", app.vkWaitForFences) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkResetFences", app.vkResetFences) &&
           LoadDeviceProc(app.vkGetDeviceProcAddr, app.device, "vkQueueSubmit", app.vkQueueSubmit);
}

bool DeviceSupportsSwapchainExtension(const AppState& app, VkPhysicalDevice physical_device) {
    uint32_t ext_count = 0u;
    VkResult res = app.vkEnumerateDeviceExtensionProperties(physical_device, nullptr, &ext_count, nullptr);
    if (res != VK_SUCCESS || ext_count == 0u) {
        return false;
    }

    std::vector<VkExtensionProperties> extensions(ext_count);
    res = app.vkEnumerateDeviceExtensionProperties(physical_device, nullptr, &ext_count, extensions.data());
    if (res != VK_SUCCESS && res != VK_INCOMPLETE) {
        return false;
    }
    extensions.resize(ext_count);

    for (const VkExtensionProperties& ext : extensions) {
        if (std::strcmp(ext.extensionName, VK_KHR_SWAPCHAIN_EXTENSION_NAME) == 0) {
            return true;
        }
    }
    return false;
}

bool SelectPhysicalDeviceAndQueue(AppState& app) {
    uint32_t device_count = 0u;
    VkResult res = app.vkEnumeratePhysicalDevices(app.instance, &device_count, nullptr);
    if (res != VK_SUCCESS || device_count == 0u) {
        return false;
    }

    std::vector<VkPhysicalDevice> devices(device_count);
    res = app.vkEnumeratePhysicalDevices(app.instance, &device_count, devices.data());
    if (res != VK_SUCCESS && res != VK_INCOMPLETE) {
        return false;
    }
    devices.resize(device_count);

    for (VkPhysicalDevice candidate : devices) {
        if (!DeviceSupportsSwapchainExtension(app, candidate)) {
            continue;
        }

        uint32_t queue_count = 0u;
        app.vkGetPhysicalDeviceQueueFamilyProperties(candidate, &queue_count, nullptr);
        if (queue_count == 0u) {
            continue;
        }

        std::vector<VkQueueFamilyProperties> queue_families(queue_count);
        app.vkGetPhysicalDeviceQueueFamilyProperties(candidate, &queue_count, queue_families.data());

        for (uint32_t family_index = 0u; family_index < queue_count; ++family_index) {
            if ((queue_families[family_index].queueFlags & VK_QUEUE_GRAPHICS_BIT) == 0u) {
                continue;
            }
            VkBool32 present_supported = VK_FALSE;
            const VkResult sup_res = app.vkGetPhysicalDeviceSurfaceSupportKHR(
                candidate,
                family_index,
                app.surface,
                &present_supported);
            if (sup_res == VK_SUCCESS && present_supported == VK_TRUE) {
                app.physical_device = candidate;
                app.queue_family_index = family_index;
                return true;
            }
        }
    }
    return false;
}

VkSurfaceFormatKHR ChooseSurfaceFormat(const std::vector<VkSurfaceFormatKHR>& formats) {
    if (formats.size() == 1u && formats[0].format == VK_FORMAT_UNDEFINED) {
        return VkSurfaceFormatKHR{ VK_FORMAT_B8G8R8A8_UNORM, VK_COLOR_SPACE_SRGB_NONLINEAR_KHR };
    }
    for (const VkSurfaceFormatKHR& fmt : formats) {
        if (fmt.format == VK_FORMAT_B8G8R8A8_UNORM &&
            fmt.colorSpace == VK_COLOR_SPACE_SRGB_NONLINEAR_KHR) {
            return fmt;
        }
    }
    return formats[0];
}

VkPresentModeKHR ChoosePresentMode(
    const std::vector<VkPresentModeKHR>& modes,
    uint32_t sync_interval) {
    if (sync_interval == 0u) {
        bool has_mailbox = false;
        for (VkPresentModeKHR mode : modes) {
            if (mode == VK_PRESENT_MODE_IMMEDIATE_KHR) {
                return VK_PRESENT_MODE_IMMEDIATE_KHR;
            }
            if (mode == VK_PRESENT_MODE_MAILBOX_KHR) {
                has_mailbox = true;
            }
        }
        if (has_mailbox) {
            return VK_PRESENT_MODE_MAILBOX_KHR;
        }
    }
    return VK_PRESENT_MODE_FIFO_KHR;
}

VkCompositeAlphaFlagBitsKHR ChooseCompositeAlpha(VkCompositeAlphaFlagsKHR supported) {
    constexpr std::array<VkCompositeAlphaFlagBitsKHR, 4> kCandidates = {
        VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR,
        VK_COMPOSITE_ALPHA_PRE_MULTIPLIED_BIT_KHR,
        VK_COMPOSITE_ALPHA_POST_MULTIPLIED_BIT_KHR,
        VK_COMPOSITE_ALPHA_INHERIT_BIT_KHR
    };
    for (VkCompositeAlphaFlagBitsKHR candidate : kCandidates) {
        if ((supported & candidate) != 0u) {
            return candidate;
        }
    }
    return VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR;
}

VkExtent2D ChooseSwapExtent(HWND hwnd, const VkSurfaceCapabilitiesKHR& caps) {
    if (caps.currentExtent.width != UINT32_MAX) {
        return caps.currentExtent;
    }

    RECT rc{};
    GetClientRect(hwnd, &rc);
    const LONG raw_w = std::max<LONG>(0, rc.right - rc.left);
    const LONG raw_h = std::max<LONG>(0, rc.bottom - rc.top);

    VkExtent2D extent{};
    extent.width = std::clamp(
        static_cast<uint32_t>(raw_w),
        caps.minImageExtent.width,
        caps.maxImageExtent.width);
    extent.height = std::clamp(
        static_cast<uint32_t>(raw_h),
        caps.minImageExtent.height,
        caps.maxImageExtent.height);
    return extent;
}

SwapchainBuildResult CreateOrRecreateSwapchain(AppState& app, uint32_t sync_interval) {
    VkSurfaceCapabilitiesKHR caps{};
    VkResult res = app.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(app.physical_device, app.surface, &caps);
    if (res != VK_SUCCESS) {
        std::printf("vkGetPhysicalDeviceSurfaceCapabilitiesKHR failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }

    const VkExtent2D extent = ChooseSwapExtent(app.hwnd, caps);
    if (extent.width == 0u || extent.height == 0u) {
        return SwapchainBuildResult::Minimized;
    }

    if ((caps.supportedUsageFlags & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) == 0u) {
        std::printf("Swapchain does not support VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT.\n");
        return SwapchainBuildResult::Failed;
    }

    uint32_t format_count = 0u;
    res = app.vkGetPhysicalDeviceSurfaceFormatsKHR(app.physical_device, app.surface, &format_count, nullptr);
    if (res != VK_SUCCESS || format_count == 0u) {
        std::printf("vkGetPhysicalDeviceSurfaceFormatsKHR failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    std::vector<VkSurfaceFormatKHR> formats(format_count);
    res = app.vkGetPhysicalDeviceSurfaceFormatsKHR(app.physical_device, app.surface, &format_count, formats.data());
    if ((res != VK_SUCCESS && res != VK_INCOMPLETE) || format_count == 0u) {
        std::printf("vkGetPhysicalDeviceSurfaceFormatsKHR read failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    formats.resize(format_count);

    uint32_t mode_count = 0u;
    res = app.vkGetPhysicalDeviceSurfacePresentModesKHR(app.physical_device, app.surface, &mode_count, nullptr);
    if (res != VK_SUCCESS || mode_count == 0u) {
        std::printf("vkGetPhysicalDeviceSurfacePresentModesKHR failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    std::vector<VkPresentModeKHR> present_modes(mode_count);
    res = app.vkGetPhysicalDeviceSurfacePresentModesKHR(
        app.physical_device,
        app.surface,
        &mode_count,
        present_modes.data());
    if ((res != VK_SUCCESS && res != VK_INCOMPLETE) || mode_count == 0u) {
        std::printf("vkGetPhysicalDeviceSurfacePresentModesKHR read failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    present_modes.resize(mode_count);

    const VkSurfaceFormatKHR chosen_format = ChooseSurfaceFormat(formats);
    const VkPresentModeKHR chosen_present_mode = ChoosePresentMode(present_modes, sync_interval);
    const VkCompositeAlphaFlagBitsKHR composite_alpha = ChooseCompositeAlpha(caps.supportedCompositeAlpha);

    uint32_t image_count = caps.minImageCount + 1u;
    if (caps.maxImageCount > 0u && image_count > caps.maxImageCount) {
        image_count = caps.maxImageCount;
    }

    res = app.vkDeviceWaitIdle(app.device);
    if (res != VK_SUCCESS) {
        std::printf("vkDeviceWaitIdle failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }

    DestroySwapchainDependents(app);

    const VkSwapchainKHR old_swapchain = app.swapchain;
    VkSwapchainCreateInfoKHR swapchain_ci{};
    swapchain_ci.sType = VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR;
    swapchain_ci.surface = app.surface;
    swapchain_ci.minImageCount = image_count;
    swapchain_ci.imageFormat = chosen_format.format;
    swapchain_ci.imageColorSpace = chosen_format.colorSpace;
    swapchain_ci.imageExtent = extent;
    swapchain_ci.imageArrayLayers = 1u;
    swapchain_ci.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
    swapchain_ci.imageSharingMode = VK_SHARING_MODE_EXCLUSIVE;
    swapchain_ci.preTransform = caps.currentTransform;
    swapchain_ci.compositeAlpha = composite_alpha;
    swapchain_ci.presentMode = chosen_present_mode;
    swapchain_ci.clipped = VK_TRUE;
    swapchain_ci.oldSwapchain = old_swapchain;

    VkSwapchainKHR new_swapchain = VK_NULL_HANDLE;
    res = app.vkCreateSwapchainKHR(app.device, &swapchain_ci, nullptr, &new_swapchain);
    if (res != VK_SUCCESS) {
        std::printf("vkCreateSwapchainKHR failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }

    if (old_swapchain != VK_NULL_HANDLE) {
        app.vkDestroySwapchainKHR(app.device, old_swapchain, nullptr);
    }

    app.swapchain = new_swapchain;
    app.swapchain_format = chosen_format.format;
    app.swapchain_extent = extent;

    uint32_t swap_image_count = 0u;
    res = app.vkGetSwapchainImagesKHR(app.device, app.swapchain, &swap_image_count, nullptr);
    if (res != VK_SUCCESS || swap_image_count == 0u) {
        std::printf("vkGetSwapchainImagesKHR failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    app.swapchain_images.resize(swap_image_count);
    res = app.vkGetSwapchainImagesKHR(app.device, app.swapchain, &swap_image_count, app.swapchain_images.data());
    if ((res != VK_SUCCESS && res != VK_INCOMPLETE) || swap_image_count == 0u) {
        std::printf("vkGetSwapchainImagesKHR read failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }
    app.swapchain_images.resize(swap_image_count);

    VkAttachmentDescription color_attachment{};
    color_attachment.format = app.swapchain_format;
    color_attachment.samples = VK_SAMPLE_COUNT_1_BIT;
    color_attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    color_attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    color_attachment.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    color_attachment.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    color_attachment.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    color_attachment.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;

    VkAttachmentReference color_ref{};
    color_ref.attachment = 0u;
    color_ref.layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    VkSubpassDescription subpass{};
    subpass.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    subpass.colorAttachmentCount = 1u;
    subpass.pColorAttachments = &color_ref;

    VkSubpassDependency dependency{};
    dependency.srcSubpass = VK_SUBPASS_EXTERNAL;
    dependency.dstSubpass = 0u;
    dependency.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dependency.srcAccessMask = 0u;
    dependency.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dependency.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    VkRenderPassCreateInfo render_pass_ci{};
    render_pass_ci.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO;
    render_pass_ci.attachmentCount = 1u;
    render_pass_ci.pAttachments = &color_attachment;
    render_pass_ci.subpassCount = 1u;
    render_pass_ci.pSubpasses = &subpass;
    render_pass_ci.dependencyCount = 1u;
    render_pass_ci.pDependencies = &dependency;

    res = app.vkCreateRenderPass(app.device, &render_pass_ci, nullptr, &app.render_pass);
    if (res != VK_SUCCESS) {
        std::printf("vkCreateRenderPass failed: %d\n", static_cast<int>(res));
        return SwapchainBuildResult::Failed;
    }

    app.swapchain_image_views.resize(app.swapchain_images.size(), VK_NULL_HANDLE);
    app.framebuffers.resize(app.swapchain_images.size(), VK_NULL_HANDLE);

    for (size_t i = 0u; i < app.swapchain_images.size(); ++i) {
        VkImageViewCreateInfo view_ci{};
        view_ci.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        view_ci.image = app.swapchain_images[i];
        view_ci.viewType = VK_IMAGE_VIEW_TYPE_2D;
        view_ci.format = app.swapchain_format;
        view_ci.components.r = VK_COMPONENT_SWIZZLE_IDENTITY;
        view_ci.components.g = VK_COMPONENT_SWIZZLE_IDENTITY;
        view_ci.components.b = VK_COMPONENT_SWIZZLE_IDENTITY;
        view_ci.components.a = VK_COMPONENT_SWIZZLE_IDENTITY;
        view_ci.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        view_ci.subresourceRange.baseMipLevel = 0u;
        view_ci.subresourceRange.levelCount = 1u;
        view_ci.subresourceRange.baseArrayLayer = 0u;
        view_ci.subresourceRange.layerCount = 1u;

        res = app.vkCreateImageView(app.device, &view_ci, nullptr, &app.swapchain_image_views[i]);
        if (res != VK_SUCCESS) {
            std::printf("vkCreateImageView failed: %d\n", static_cast<int>(res));
            return SwapchainBuildResult::Failed;
        }

        VkFramebufferCreateInfo fb_ci{};
        fb_ci.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO;
        fb_ci.renderPass = app.render_pass;
        fb_ci.attachmentCount = 1u;
        fb_ci.pAttachments = &app.swapchain_image_views[i];
        fb_ci.width = app.swapchain_extent.width;
        fb_ci.height = app.swapchain_extent.height;
        fb_ci.layers = 1u;

        res = app.vkCreateFramebuffer(app.device, &fb_ci, nullptr, &app.framebuffers[i]);
        if (res != VK_SUCCESS) {
            std::printf("vkCreateFramebuffer failed: %d\n", static_cast<int>(res));
            return SwapchainBuildResult::Failed;
        }
    }

    return SwapchainBuildResult::Ok;
}

} // namespace

int main(int argc, char** argv) {
    const cadence::sandbox::SandboxCommonOptions opts = cadence::sandbox::ParseCommonOptions(argc, argv);
    const uint32_t sync_interval = opts.sync_interval_specified ? opts.sync_interval : 0u;

    AppState app{};
    WindowState win_state{};
    bool resize_triggered = false;

    // Load vulkan-1.dll BEFORE loading Cadence.Hook so vulkan_hook::TryInstall() detects it immediately.
    app.vulkan_module = LoadLibraryW(L"vulkan-1.dll");
    if (app.vulkan_module == nullptr) {
        const char* note = "vulkan-1.dll not available";
        std::printf("%s\n", note);
        std::fflush(stdout);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            {},
            kExitCodeSkipped,
            note);
        return kExitCodeSkipped;
    }

    app.vkGetInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>(
        GetProcAddress(app.vulkan_module, "vkGetInstanceProcAddr"));
    if (app.vkGetInstanceProcAddr == nullptr) {
        const char* note = "vulkan-1.dll not available";
        std::printf("%s (missing vkGetInstanceProcAddr)\n", note);
        std::fflush(stdout);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            {},
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    // Load hook AFTER vulkan-1.dll is loaded and BEFORE calling vkCreateInstance.
    app.hook_result = cadence::sandbox::LoadCadenceHookAndWait(opts.load_hook_path);

    // Re-fetch vkGetInstanceProcAddr after hook initialization.
    app.vkGetInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>(
        GetProcAddress(app.vulkan_module, "vkGetInstanceProcAddr"));
    if (app.vkGetInstanceProcAddr == nullptr) {
        const char* note = "vkGetInstanceProcAddr unavailable after hook load";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    if (!LoadInstanceProc(
            app.vkGetInstanceProcAddr,
            nullptr,
            "vkEnumerateInstanceExtensionProperties",
            app.vkEnumerateInstanceExtensionProperties) ||
        !LoadInstanceProc(
            app.vkGetInstanceProcAddr,
            nullptr,
            "vkCreateInstance",
            app.vkCreateInstance)) {
        const char* note = "Required Vulkan loader entry points missing";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    if (!HasRequiredInstanceExtensions(app)) {
        const char* note = "Required Vulkan surface extensions not available";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    VkApplicationInfo app_info{};
    app_info.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
    app_info.pApplicationName = "Cadence Validation Sandbox (Vulkan)";
    app_info.applicationVersion = 1u;
    app_info.pEngineName = "CadenceSandbox";
    app_info.engineVersion = 1u;
    app_info.apiVersion = VK_API_VERSION_1_0;

    constexpr std::array<const char*, 2> kInstanceExtensions = {
        VK_KHR_SURFACE_EXTENSION_NAME,
        VK_KHR_WIN32_SURFACE_EXTENSION_NAME
    };

    VkInstanceCreateInfo instance_ci{};
    instance_ci.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    instance_ci.pApplicationInfo = &app_info;
    instance_ci.enabledExtensionCount = static_cast<uint32_t>(kInstanceExtensions.size());
    instance_ci.ppEnabledExtensionNames = kInstanceExtensions.data();

    VkResult res = app.vkCreateInstance(&instance_ci, nullptr, &app.instance);
    if (res != VK_SUCCESS) {
        const char* note = "vkCreateInstance failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    if (!LoadInstanceFunctions(app)) {
        const char* note = "Failed to resolve Vulkan instance functions";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    app.hinstance = GetModuleHandleW(nullptr);
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.style = CS_HREDRAW | CS_VREDRAW;
    wc.lpfnWndProc = WindowProc;
    wc.hInstance = app.hinstance;
    wc.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512)); // IDC_ARROW
    wc.lpszClassName = kWindowClassName;
    if (RegisterClassExW(&wc) == 0) {
        const char* note = "RegisterClassExW failed";
        std::printf("%s (err=%lu)\n", note, static_cast<unsigned long>(GetLastError()));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }
    app.window_class_registered = true;

    RECT window_rect{ 0, 0, kInitialClientWidth, kInitialClientHeight };
    AdjustWindowRectEx(&window_rect, WS_OVERLAPPEDWINDOW, FALSE, 0u);

    app.hwnd = CreateWindowExW(
        0u,
        kWindowClassName,
        kWindowTitle,
        WS_OVERLAPPEDWINDOW,
        CW_USEDEFAULT,
        CW_USEDEFAULT,
        window_rect.right - window_rect.left,
        window_rect.bottom - window_rect.top,
        nullptr,
        nullptr,
        app.hinstance,
        &win_state);
    if (app.hwnd == nullptr) {
        const char* note = "CreateWindowExW failed";
        std::printf("%s (err=%lu)\n", note, static_cast<unsigned long>(GetLastError()));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    ShowWindow(app.hwnd, SW_SHOW);
    UpdateWindow(app.hwnd);

    VkWin32SurfaceCreateInfoKHR surface_ci{};
    surface_ci.sType = VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR;
    surface_ci.hinstance = app.hinstance;
    surface_ci.hwnd = app.hwnd;

    res = app.vkCreateWin32SurfaceKHR(app.instance, &surface_ci, nullptr, &app.surface);
    if (res != VK_SUCCESS) {
        const char* note = "vkCreateWin32SurfaceKHR failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    if (!SelectPhysicalDeviceAndQueue(app)) {
        const char* note = "No Vulkan graphics/present device found";
        std::printf("%s\n", note);
        std::fflush(stdout);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeSkipped,
            note);
        CleanupApp(app);
        return kExitCodeSkipped;
    }

    const float queue_priority = 1.0f;
    VkDeviceQueueCreateInfo queue_ci{};
    queue_ci.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
    queue_ci.queueFamilyIndex = app.queue_family_index;
    queue_ci.queueCount = 1u;
    queue_ci.pQueuePriorities = &queue_priority;

    constexpr std::array<const char*, 1> kDeviceExtensions = {
        VK_KHR_SWAPCHAIN_EXTENSION_NAME
    };

    VkDeviceCreateInfo device_ci{};
    device_ci.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
    device_ci.queueCreateInfoCount = 1u;
    device_ci.pQueueCreateInfos = &queue_ci;
    device_ci.enabledExtensionCount = static_cast<uint32_t>(kDeviceExtensions.size());
    device_ci.ppEnabledExtensionNames = kDeviceExtensions.data();

    res = app.vkCreateDevice(app.physical_device, &device_ci, nullptr, &app.device);
    if (res != VK_SUCCESS) {
        const char* note = "vkCreateDevice failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    if (!LoadDeviceFunctions(app)) {
        const char* note = "Failed to resolve Vulkan device functions";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    app.vkGetDeviceQueue(app.device, app.queue_family_index, 0u, &app.queue);

    if (CreateOrRecreateSwapchain(app, sync_interval) != SwapchainBuildResult::Ok) {
        const char* note = "Initial Vulkan swapchain creation failed";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }
    win_state.resize_pending = false;

    VkCommandPoolCreateInfo pool_ci{};
    pool_ci.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
    pool_ci.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    pool_ci.queueFamilyIndex = app.queue_family_index;

    res = app.vkCreateCommandPool(app.device, &pool_ci, nullptr, &app.command_pool);
    if (res != VK_SUCCESS) {
        const char* note = "vkCreateCommandPool failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    VkCommandBufferAllocateInfo cmd_alloc_ci{};
    cmd_alloc_ci.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
    cmd_alloc_ci.commandPool = app.command_pool;
    cmd_alloc_ci.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cmd_alloc_ci.commandBufferCount = 1u;

    res = app.vkAllocateCommandBuffers(app.device, &cmd_alloc_ci, &app.command_buffer);
    if (res != VK_SUCCESS) {
        const char* note = "vkAllocateCommandBuffers failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    VkSemaphoreCreateInfo semaphore_ci{};
    semaphore_ci.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO;
    if (app.vkCreateSemaphore(app.device, &semaphore_ci, nullptr, &app.image_available_semaphore) != VK_SUCCESS ||
        app.vkCreateSemaphore(app.device, &semaphore_ci, nullptr, &app.render_finished_semaphore) != VK_SUCCESS) {
        const char* note = "vkCreateSemaphore failed";
        std::printf("%s\n", note);
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    VkFenceCreateInfo fence_ci{};
    fence_ci.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
    fence_ci.flags = VK_FENCE_CREATE_SIGNALED_BIT;
    res = app.vkCreateFence(app.device, &fence_ci, nullptr, &app.in_flight_fence);
    if (res != VK_SUCCESS) {
        const char* note = "vkCreateFence failed";
        std::printf("%s: %d\n", note, static_cast<int>(res));
        cadence::sandbox::WriteMetricsJson(
            opts.metrics_json_path,
            "Vulkan",
            {},
            false,
            app.hook_result,
            kExitCodeError,
            note);
        CleanupApp(app);
        return kExitCodeError;
    }

    LARGE_INTEGER qpc_freq{};
    QueryPerformanceFrequency(&qpc_freq);
    LARGE_INTEGER prev_counter{};
    bool has_prev_frame_time = false;

    std::vector<double> frame_times_ms;
    if (opts.max_frames > 1u) {
        frame_times_ms.reserve(static_cast<size_t>(opts.max_frames - 1u));
    }

    uint64_t frame = 0u;
    int exit_code = 0;
    const char* exit_note = "";
    bool swapchain_needs_recreate = false;

    while (!win_state.quit_requested) {
        MSG msg{};
        while (PeekMessageW(&msg, nullptr, 0u, 0u, PM_REMOVE)) {
            if (msg.message == WM_QUIT) {
                win_state.quit_requested = true;
                break;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (win_state.quit_requested) {
            break;
        }

        if (opts.resize_at_frame > 0u && frame == opts.resize_at_frame && !resize_triggered) {
            resize_triggered = true;
            cadence::sandbox::TriggerWindowResize(app.hwnd, kResizeWidth, kResizeHeight);
            swapchain_needs_recreate = true;
        }

        if (win_state.resize_pending) {
            swapchain_needs_recreate = true;
        }

        if (swapchain_needs_recreate) {
            win_state.resize_pending = false;
            const SwapchainBuildResult rebuild_res = CreateOrRecreateSwapchain(app, sync_interval);
            if (rebuild_res == SwapchainBuildResult::Minimized) {
                Sleep(16u);
                continue;
            }
            if (rebuild_res == SwapchainBuildResult::Failed) {
                exit_code = kExitCodeError;
                exit_note = "Swapchain recreation failed";
                break;
            }
            swapchain_needs_recreate = false;
        }

        if (app.render_pass == VK_NULL_HANDLE || app.swapchain == VK_NULL_HANDLE) {
            Sleep(16u);
            swapchain_needs_recreate = true;
            continue;
        }

        res = app.vkWaitForFences(app.device, 1u, &app.in_flight_fence, VK_TRUE, UINT64_MAX);
        if (res != VK_SUCCESS) {
            std::printf("vkWaitForFences failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkWaitForFences failed";
            break;
        }

        uint32_t image_index = 0u;
        const VkResult acquire_res = app.vkAcquireNextImageKHR(
            app.device,
            app.swapchain,
            UINT64_MAX,
            app.image_available_semaphore,
            VK_NULL_HANDLE,
            &image_index);
        if (acquire_res == VK_ERROR_OUT_OF_DATE_KHR) {
            swapchain_needs_recreate = true;
            continue;
        }
        if (acquire_res != VK_SUCCESS && acquire_res != VK_SUBOPTIMAL_KHR) {
            std::printf("vkAcquireNextImageKHR failed: %d\n", static_cast<int>(acquire_res));
            exit_code = kExitCodeError;
            exit_note = "vkAcquireNextImageKHR failed";
            break;
        }

        res = app.vkResetFences(app.device, 1u, &app.in_flight_fence);
        if (res != VK_SUCCESS) {
            std::printf("vkResetFences failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkResetFences failed";
            break;
        }

        res = app.vkResetCommandBuffer(app.command_buffer, 0u);
        if (res != VK_SUCCESS) {
            std::printf("vkResetCommandBuffer failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkResetCommandBuffer failed";
            break;
        }

        VkCommandBufferBeginInfo begin_info{};
        begin_info.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO;
        begin_info.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;

        res = app.vkBeginCommandBuffer(app.command_buffer, &begin_info);
        if (res != VK_SUCCESS) {
            std::printf("vkBeginCommandBuffer failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkBeginCommandBuffer failed";
            break;
        }

        const double phase = static_cast<double>(frame) * 0.04;
        VkClearValue clear_value{};
        clear_value.color.float32[0] = static_cast<float>(0.15 + 0.15 * std::sin(phase));
        clear_value.color.float32[1] = static_cast<float>(0.25 + 0.20 * std::sin(phase + 2.094));
        clear_value.color.float32[2] = static_cast<float>(0.45 + 0.35 * std::sin(phase + 4.188));
        clear_value.color.float32[3] = 1.0f;

        VkRenderPassBeginInfo rp_begin{};
        rp_begin.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO;
        rp_begin.renderPass = app.render_pass;
        rp_begin.framebuffer = app.framebuffers[image_index];
        rp_begin.renderArea.offset = { 0, 0 };
        rp_begin.renderArea.extent = app.swapchain_extent;
        rp_begin.clearValueCount = 1u;
        rp_begin.pClearValues = &clear_value;

        app.vkCmdBeginRenderPass(app.command_buffer, &rp_begin, VK_SUBPASS_CONTENTS_INLINE);
        app.vkCmdEndRenderPass(app.command_buffer);

        res = app.vkEndCommandBuffer(app.command_buffer);
        if (res != VK_SUCCESS) {
            std::printf("vkEndCommandBuffer failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkEndCommandBuffer failed";
            break;
        }

        constexpr std::array<VkPipelineStageFlags, 1> kWaitStages = {
            VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT
        };

        VkSubmitInfo submit_info{};
        submit_info.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
        submit_info.waitSemaphoreCount = 1u;
        submit_info.pWaitSemaphores = &app.image_available_semaphore;
        submit_info.pWaitDstStageMask = kWaitStages.data();
        submit_info.commandBufferCount = 1u;
        submit_info.pCommandBuffers = &app.command_buffer;
        submit_info.signalSemaphoreCount = 1u;
        submit_info.pSignalSemaphores = &app.render_finished_semaphore;

        res = app.vkQueueSubmit(app.queue, 1u, &submit_info, app.in_flight_fence);
        if (res != VK_SUCCESS) {
            std::printf("vkQueueSubmit failed: %d\n", static_cast<int>(res));
            exit_code = kExitCodeError;
            exit_note = "vkQueueSubmit failed";
            break;
        }

        VkPresentInfoKHR present_info{};
        present_info.sType = VK_STRUCTURE_TYPE_PRESENT_INFO_KHR;
        present_info.waitSemaphoreCount = 1u;
        present_info.pWaitSemaphores = &app.render_finished_semaphore;
        present_info.swapchainCount = 1u;
        present_info.pSwapchains = &app.swapchain;
        present_info.pImageIndices = &image_index;

        const VkResult present_res = app.vkQueuePresentKHR(app.queue, &present_info);
        if (present_res == VK_ERROR_OUT_OF_DATE_KHR ||
            present_res == VK_SUBOPTIMAL_KHR ||
            acquire_res == VK_SUBOPTIMAL_KHR) {
            swapchain_needs_recreate = true;
        } else if (present_res != VK_SUCCESS) {
            std::printf("vkQueuePresentKHR failed: %d\n", static_cast<int>(present_res));
            exit_code = kExitCodeError;
            exit_note = "vkQueuePresentKHR failed";
            break;
        }

        LARGE_INTEGER now_counter{};
        QueryPerformanceCounter(&now_counter);
        if (has_prev_frame_time && qpc_freq.QuadPart > 0) {
            const double dt_ms =
                (static_cast<double>(now_counter.QuadPart - prev_counter.QuadPart) * 1000.0) /
                static_cast<double>(qpc_freq.QuadPart);
            frame_times_ms.push_back(dt_ms);
        }
        prev_counter = now_counter;
        has_prev_frame_time = true;

        ++frame;
        if (opts.max_frames > 0u && frame >= opts.max_frames) {
            break;
        }
    }

    CleanupApp(app);

    const cadence::sandbox::FrameStatsSummary stats =
        cadence::sandbox::ComputeFrameStats(std::move(frame_times_ms), frame);
    std::printf(
        "frames=%llu median_frame_ms=%.3f p99_frame_ms=%.3f\n",
        static_cast<unsigned long long>(stats.frames),
        stats.median_ms,
        stats.p99_ms);
    std::fflush(stdout);

    cadence::sandbox::WriteMetricsJson(
        opts.metrics_json_path,
        "Vulkan",
        stats,
        resize_triggered,
        app.hook_result,
        exit_code,
        exit_note);
    return exit_code;
}

#else

int main() {
    return 0;
}

#endif
