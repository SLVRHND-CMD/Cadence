#include "vulkan_hook.h"
#include "hook_runtime.h"
#include "overlay_renderer.h"

#include <windows.h>
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#ifndef VK_USE_PLATFORM_WIN32_KHR
#define VK_USE_PLATFORM_WIN32_KHR
#endif
#include <vulkan/vulkan.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace consolemode::vulkan_hook {

namespace {

struct DeviceTrack {
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice physical_device = VK_NULL_HANDLE;
    uint32_t api_version = VK_API_VERSION_1_0;
    uint32_t graphics_queue_family = 0;
    VkQueue graphics_queue = VK_NULL_HANDLE;
    std::unordered_set<VkQueue> graphics_queues;
    PFN_vkGetDeviceProcAddr get_device_proc_addr = nullptr;
    PFN_vkGetSwapchainImagesKHR get_swapchain_images = nullptr;
};

struct SwapchainTrack {
    VkDevice device = VK_NULL_HANDLE;
    VkSurfaceKHR surface = VK_NULL_HANDLE;
    HWND hwnd = nullptr;
    VkFormat format = VK_FORMAT_B8G8R8A8_UNORM;
    VkExtent2D extent{};
    uint32_t min_image_count = 2;
    bool color_attachment_supported = false;
    std::vector<VkImage> images;
};

struct VulkanOverlayArgs {
    overlay::VulkanOverlayFrameContext ctx{};
    VkSemaphore overlay_signal_semaphore = VK_NULL_HANDLE;
};

std::mutex g_vk_hook_mutex;
std::mutex g_vk_track_mutex;
std::atomic<bool> g_hooked{false};
std::atomic<bool> g_in_internal_vk_create{false};

struct DeviceDispatch {
    PFN_vkQueuePresentKHR queue_present = nullptr;
    PFN_vkCreateSwapchainKHR create_swapchain = nullptr;
    PFN_vkDestroySwapchainKHR destroy_swapchain = nullptr;
    PFN_vkGetDeviceQueue get_device_queue = nullptr;
    PFN_vkGetDeviceQueue2 get_device_queue2 = nullptr;
    PFN_vkDestroyDevice destroy_device = nullptr;
};

std::unordered_map<VkInstance, uint32_t> g_instances;
std::unordered_map<VkPhysicalDevice, VkInstance> g_physical_devices;
std::unordered_map<VkSurfaceKHR, HWND> g_surfaces;
std::unordered_map<VkDevice, DeviceTrack> g_devices;
std::unordered_map<VkSwapchainKHR, SwapchainTrack> g_swapchains;
std::unordered_map<VkDevice, DeviceDispatch> g_device_dispatch;
std::unordered_map<VkQueue, VkDevice> g_queue_to_device;

// Loader exports (vulkan-1.dll)
PFN_vkQueuePresentKHR g_orig_vk_queue_present = nullptr;
PFN_vkCreateInstance g_orig_vk_create_instance = nullptr;
PFN_vkDestroyInstance g_orig_vk_destroy_instance = nullptr;
PFN_vkEnumeratePhysicalDevices g_orig_vk_enum_phys_devices = nullptr;
PFN_vkCreateWin32SurfaceKHR g_orig_vk_create_win32_surface = nullptr;
PFN_vkDestroySurfaceKHR g_orig_vk_destroy_surface = nullptr;
PFN_vkCreateDevice g_orig_vk_create_device = nullptr;
PFN_vkDestroyDevice g_orig_vk_destroy_device = nullptr;
PFN_vkGetDeviceQueue g_orig_vk_get_device_queue = nullptr;
PFN_vkGetDeviceQueue2 g_orig_vk_get_device_queue2 = nullptr;
PFN_vkCreateSwapchainKHR g_orig_vk_create_swapchain = nullptr;
PFN_vkDestroySwapchainKHR g_orig_vk_destroy_swapchain = nullptr;
PFN_vkGetInstanceProcAddr g_orig_vk_get_instance_proc_addr = nullptr;
PFN_vkGetDeviceProcAddr g_orig_vk_get_device_proc_addr = nullptr;

// Direct ICD hooks (distinct driver entrypoints resolved via vkGetDeviceProcAddr)
PFN_vkQueuePresentKHR g_orig_icd_queue_present = nullptr;
PFN_vkCreateSwapchainKHR g_orig_icd_create_swapchain = nullptr;
PFN_vkDestroySwapchainKHR g_orig_icd_destroy_swapchain = nullptr;

void* g_loader_queue_present_addr = nullptr;
void* g_loader_create_swapchain_addr = nullptr;
void* g_loader_destroy_swapchain_addr = nullptr;

struct ScopedInternalVkCreate {
    bool active = false;
    ScopedInternalVkCreate() {
        active = !g_in_internal_vk_create.exchange(true, std::memory_order_acq_rel);
    }
    ~ScopedInternalVkCreate() {
        if (active) {
            g_in_internal_vk_create.store(false, std::memory_order_release);
        }
    }
};

uint32_t SelectGraphicsQueueFamily(
    VkInstance instance,
    VkPhysicalDevice physical_device,
    const VkDeviceCreateInfo* create_info) {
    uint32_t fallback = 0;
    if (create_info != nullptr && create_info->queueCreateInfoCount > 0 && create_info->pQueueCreateInfos != nullptr) {
        fallback = create_info->pQueueCreateInfos[0].queueFamilyIndex;
    }

    if (instance == VK_NULL_HANDLE || physical_device == VK_NULL_HANDLE || g_orig_vk_get_instance_proc_addr == nullptr) {
        return fallback;
    }

    auto enum_qfp = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(
        g_orig_vk_get_instance_proc_addr(instance, "vkGetPhysicalDeviceQueueFamilyProperties"));
    if (enum_qfp == nullptr) {
        return fallback;
    }

    uint32_t count = 0;
    enum_qfp(physical_device, &count, nullptr);
    if (count == 0) {
        return fallback;
    }

    std::vector<VkQueueFamilyProperties> props(count);
    enum_qfp(physical_device, &count, props.data());

    if (create_info != nullptr && create_info->pQueueCreateInfos != nullptr) {
        for (uint32_t i = 0; i < create_info->queueCreateInfoCount; ++i) {
            const uint32_t family = create_info->pQueueCreateInfos[i].queueFamilyIndex;
            if (family < props.size() && (props[family].queueFlags & VK_QUEUE_GRAPHICS_BIT) != 0u) {
                return family;
            }
        }
    }

    for (uint32_t family = 0; family < static_cast<uint32_t>(props.size()); ++family) {
        if ((props[family].queueFlags & VK_QUEUE_GRAPHICS_BIT) != 0u) {
            return family;
        }
    }

    return fallback;
}

void VulkanOverlayCallback(
    const PacerTelemetry& telemetry,
    uint32_t active_flags,
    OverlayState& state,
    bool& out_config_changed,
    void* user_data) {
    auto* args = static_cast<VulkanOverlayArgs*>(user_data);
    if (args == nullptr) {
        out_config_changed = false;
        return;
    }

    args->overlay_signal_semaphore = overlay::RenderVulkanFrame(
        args->ctx,
        telemetry,
        active_flags,
        state,
        out_config_changed);
}

thread_local int t_create_swapchain_depth = 0;
thread_local int t_destroy_swapchain_depth = 0;

struct ScopedCreateSwapchainDepth {
    int depth_before = 0;
    ScopedCreateSwapchainDepth() : depth_before(t_create_swapchain_depth++) {}
    ~ScopedCreateSwapchainDepth() { --t_create_swapchain_depth; }
};

struct ScopedDestroySwapchainDepth {
    int depth_before = 0;
    ScopedDestroySwapchainDepth() : depth_before(t_destroy_swapchain_depth++) {}
    ~ScopedDestroySwapchainDepth() { --t_destroy_swapchain_depth; }
};

VkResult HandleVkCreateSwapchain(
    VkDevice device,
    const VkSwapchainCreateInfoKHR* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkSwapchainKHR* pSwapchain,
    PFN_vkCreateSwapchainKHR orig_fn) {
    if (orig_fn == nullptr) {
        return VK_ERROR_INITIALIZATION_FAILED;
    }
    ScopedCreateSwapchainDepth depth_guard;
    const VkResult res = orig_fn(device, pCreateInfo, pAllocator, pSwapchain);
    if (depth_guard.depth_before > 0 ||
        res != VK_SUCCESS || pCreateInfo == nullptr || pSwapchain == nullptr || *pSwapchain == VK_NULL_HANDLE ||
        g_in_internal_vk_create.load(std::memory_order_acquire)) {
        return res;
    }

    SwapchainTrack track{};
    track.device = device;
    track.surface = pCreateInfo->surface;
    track.format = pCreateInfo->imageFormat;
    track.extent = pCreateInfo->imageExtent;
    track.min_image_count = std::max(2u, pCreateInfo->minImageCount);
    track.color_attachment_supported = (pCreateInfo->imageUsage & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) != 0u;

    PFN_vkGetSwapchainImagesKHR get_images_fn = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto surf_it = g_surfaces.find(pCreateInfo->surface);
        if (surf_it != g_surfaces.end()) {
            track.hwnd = surf_it->second;
        }

        auto dev_it = g_devices.find(device);
        if (dev_it != g_devices.end()) {
            if (dev_it->second.get_swapchain_images == nullptr && dev_it->second.get_device_proc_addr != nullptr) {
                dev_it->second.get_swapchain_images = reinterpret_cast<PFN_vkGetSwapchainImagesKHR>(
                    dev_it->second.get_device_proc_addr(device, "vkGetSwapchainImagesKHR"));
            }
            get_images_fn = dev_it->second.get_swapchain_images;
        }
    }

    if (get_images_fn != nullptr) {
        uint32_t img_count = 0;
        if (get_images_fn(device, *pSwapchain, &img_count, nullptr) == VK_SUCCESS && img_count > 0) {
            track.images.resize(img_count);
            if (get_images_fn(device, *pSwapchain, &img_count, track.images.data()) != VK_SUCCESS) {
                track.images.clear();
            } else {
                track.images.resize(img_count);
            }
        }
    }

    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_swapchains[*pSwapchain] = std::move(track);
    }

    return res;
}

void HandleVkDestroySwapchain(
    VkDevice device,
    VkSwapchainKHR swapchain,
    const VkAllocationCallbacks* pAllocator,
    PFN_vkDestroySwapchainKHR orig_fn) {
    if (orig_fn == nullptr) {
        return;
    }
    ScopedDestroySwapchainDepth depth_guard;
    if (depth_guard.depth_before == 0 &&
        swapchain != VK_NULL_HANDLE &&
        !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        {
            std::lock_guard<std::mutex> lock(g_vk_track_mutex);
            g_swapchains.erase(swapchain);
        }
        overlay::OnVulkanSwapchainDestroying(device, swapchain);
    }

    orig_fn(device, swapchain, pAllocator);
}

VkResult HandleVkQueuePresent(
    VkQueue queue,
    const VkPresentInfoKHR* pPresentInfo,
    PFN_vkQueuePresentKHR orig_fn) {
    if (orig_fn == nullptr) {
        return VK_ERROR_INITIALIZATION_FAILED;
    }
    hook_runtime::ScopedPresentScope scope;
    if (scope.DepthBefore() > 0 ||
        pPresentInfo == nullptr ||
        g_in_internal_vk_create.load(std::memory_order_acquire)) {
        return orig_fn(queue, pPresentInfo);
    }

    std::vector<VkImage> images_copy;
    VulkanOverlayArgs cb_args{};
    bool can_render_overlay = false;

    if (pPresentInfo->swapchainCount == 1u &&
        pPresentInfo->pSwapchains != nullptr &&
        pPresentInfo->pImageIndices != nullptr &&
        g_orig_vk_get_instance_proc_addr != nullptr) {
        const VkSwapchainKHR swapchain = pPresentInfo->pSwapchains[0];
        const uint32_t image_index = pPresentInfo->pImageIndices[0];

        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto sc_it = g_swapchains.find(swapchain);
        if (sc_it != g_swapchains.end()) {
            const SwapchainTrack& sc = sc_it->second;
            auto dev_it = g_devices.find(sc.device);
            if (dev_it != g_devices.end()) {
                const DeviceTrack& dev = dev_it->second;
                if (sc.color_attachment_supported &&
                    sc.hwnd != nullptr &&
                    !sc.images.empty() &&
                    image_index < static_cast<uint32_t>(sc.images.size()) &&
                    (dev.graphics_queue == queue ||
                     dev.graphics_queues.find(queue) != dev.graphics_queues.end()) &&
                    dev.get_device_proc_addr != nullptr) {
                    images_copy = sc.images;
                    cb_args.ctx.instance = dev.instance;
                    cb_args.ctx.physical_device = dev.physical_device;
                    cb_args.ctx.device = sc.device;
                    cb_args.ctx.queue = queue;
                    cb_args.ctx.queue_family_index = dev.graphics_queue_family;
                    cb_args.ctx.api_version = dev.api_version;
                    cb_args.ctx.swapchain = swapchain;
                    cb_args.ctx.hwnd = sc.hwnd;
                    cb_args.ctx.image_format = sc.format;
                    cb_args.ctx.extent = sc.extent;
                    cb_args.ctx.min_image_count = sc.min_image_count;
                    cb_args.ctx.images = images_copy.data();
                    cb_args.ctx.image_count = static_cast<uint32_t>(images_copy.size());
                    cb_args.ctx.image_index = image_index;
                    cb_args.ctx.wait_semaphores = pPresentInfo->pWaitSemaphores;
                    cb_args.ctx.wait_semaphore_count = pPresentInfo->waitSemaphoreCount;
                    cb_args.ctx.get_instance_proc_addr = g_orig_vk_get_instance_proc_addr;
                    cb_args.ctx.get_device_proc_addr = dev.get_device_proc_addr;
                    can_render_overlay = true;
                }
            }
        }
    }

    hook_runtime::ProcessPresentBoundary(
        ipc::GraphicsApi::Vulkan,
        scope.DepthBefore(),
        can_render_overlay ? &VulkanOverlayCallback : nullptr,
        can_render_overlay ? &cb_args : nullptr);

    if (cb_args.overlay_signal_semaphore != VK_NULL_HANDLE) {
        VkPresentInfoKHR modified = *pPresentInfo;
        modified.waitSemaphoreCount = 1u;
        modified.pWaitSemaphores = &cb_args.overlay_signal_semaphore;
        return orig_fn(queue, &modified);
    }

    return orig_fn(queue, pPresentInfo);
}

VkResult VKAPI_CALL HookedVkCreateInstance(
    const VkInstanceCreateInfo* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkInstance* pInstance) {
    const VkResult res = g_orig_vk_create_instance(pCreateInfo, pAllocator, pInstance);
    if (res == VK_SUCCESS && pInstance != nullptr && *pInstance != VK_NULL_HANDLE &&
        !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        uint32_t api_ver = VK_API_VERSION_1_0;
        if (pCreateInfo != nullptr && pCreateInfo->pApplicationInfo != nullptr &&
            pCreateInfo->pApplicationInfo->apiVersion != 0u) {
            api_ver = pCreateInfo->pApplicationInfo->apiVersion;
        }
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_instances[*pInstance] = api_ver;
    }
    return res;
}

void VKAPI_CALL HookedVkDestroyInstance(
    VkInstance instance,
    const VkAllocationCallbacks* pAllocator) {
    if (instance != VK_NULL_HANDLE && !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_instances.erase(instance);
        for (auto it = g_physical_devices.begin(); it != g_physical_devices.end(); ) {
            if (it->second == instance) {
                it = g_physical_devices.erase(it);
            } else {
                ++it;
            }
        }
    }
    g_orig_vk_destroy_instance(instance, pAllocator);
}

VkResult VKAPI_CALL HookedVkEnumeratePhysicalDevices(
    VkInstance instance,
    uint32_t* pPhysicalDeviceCount,
    VkPhysicalDevice* pPhysicalDevices) {
    const VkResult res = g_orig_vk_enum_phys_devices(instance, pPhysicalDeviceCount, pPhysicalDevices);
    if ((res == VK_SUCCESS || res == VK_INCOMPLETE) &&
        pPhysicalDeviceCount != nullptr &&
        pPhysicalDevices != nullptr &&
        !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        for (uint32_t i = 0; i < *pPhysicalDeviceCount; ++i) {
            if (pPhysicalDevices[i] != VK_NULL_HANDLE) {
                g_physical_devices[pPhysicalDevices[i]] = instance;
            }
        }
    }
    return res;
}

VkResult VKAPI_CALL HookedVkCreateWin32SurfaceKHR(
    VkInstance instance,
    const VkWin32SurfaceCreateInfoKHR* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkSurfaceKHR* pSurface) {
    const VkResult res = g_orig_vk_create_win32_surface(instance, pCreateInfo, pAllocator, pSurface);
    if (res == VK_SUCCESS &&
        pCreateInfo != nullptr &&
        pSurface != nullptr &&
        *pSurface != VK_NULL_HANDLE &&
        !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_surfaces[*pSurface] = pCreateInfo->hwnd;
    }
    return res;
}

void VKAPI_CALL HookedVkDestroySurfaceKHR(
    VkInstance instance,
    VkSurfaceKHR surface,
    const VkAllocationCallbacks* pAllocator) {
    if (surface != VK_NULL_HANDLE && !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_surfaces.erase(surface);
    }
    g_orig_vk_destroy_surface(instance, surface, pAllocator);
}

VkResult VKAPI_CALL HookedVkCreateDevice(
    VkPhysicalDevice physicalDevice,
    const VkDeviceCreateInfo* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkDevice* pDevice) {
    const VkResult res = g_orig_vk_create_device(physicalDevice, pCreateInfo, pAllocator, pDevice);
    if (res == VK_SUCCESS && pDevice != nullptr && *pDevice != VK_NULL_HANDLE &&
        !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        VkInstance instance = VK_NULL_HANDLE;
        uint32_t api_ver = VK_API_VERSION_1_0;
        {
            std::lock_guard<std::mutex> lock(g_vk_track_mutex);
            auto phys_it = g_physical_devices.find(physicalDevice);
            if (phys_it != g_physical_devices.end()) {
                instance = phys_it->second;
                auto inst_it = g_instances.find(instance);
                if (inst_it != g_instances.end()) {
                    api_ver = inst_it->second;
                }
            }
        }

        DeviceTrack track{};
        track.instance = instance;
        track.physical_device = physicalDevice;
        track.api_version = api_ver;
        track.graphics_queue_family = SelectGraphicsQueueFamily(instance, physicalDevice, pCreateInfo);
        track.get_device_proc_addr = g_orig_vk_get_device_proc_addr;

        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_devices[*pDevice] = track;
    }
    return res;
}

void VKAPI_CALL HookedVkDestroyDevice(
    VkDevice device,
    const VkAllocationCallbacks* pAllocator) {
    if (device != VK_NULL_HANDLE && !g_in_internal_vk_create.load(std::memory_order_acquire)) {
        {
            std::lock_guard<std::mutex> lock(g_vk_track_mutex);
            g_devices.erase(device);
            for (auto it = g_swapchains.begin(); it != g_swapchains.end(); ) {
                if (it->second.device == device) {
                    it = g_swapchains.erase(it);
                } else {
                    ++it;
                }
            }
            for (auto q_it = g_queue_to_device.begin(); q_it != g_queue_to_device.end();) {
                if (q_it->second == device) {
                    q_it = g_queue_to_device.erase(q_it);
                } else {
                    ++q_it;
                }
            }
            g_device_dispatch.erase(device);
        }
        overlay::OnVulkanDeviceDestroying(device);
    }

    g_orig_vk_destroy_device(device, pAllocator);
}

void RecordDeviceQueue(VkDevice device, uint32_t queueFamilyIndex, uint32_t queueIndex, VkQueue queue) {
    if (queue == VK_NULL_HANDLE || g_in_internal_vk_create.load(std::memory_order_acquire)) {
        return;
    }

    std::lock_guard<std::mutex> lock(g_vk_track_mutex);
    g_queue_to_device[queue] = device;
    auto it = g_devices.find(device);
    if (it != g_devices.end() && queueFamilyIndex == it->second.graphics_queue_family) {
        it->second.graphics_queues.insert(queue);
        if (it->second.graphics_queue == VK_NULL_HANDLE || queueIndex == 0u) {
            it->second.graphics_queue = queue;
        }
    }
}

void VKAPI_CALL HookedVkGetDeviceQueue(
    VkDevice device,
    uint32_t queueFamilyIndex,
    uint32_t queueIndex,
    VkQueue* pQueue) {
    g_orig_vk_get_device_queue(device, queueFamilyIndex, queueIndex, pQueue);
    if (pQueue != nullptr) {
        RecordDeviceQueue(device, queueFamilyIndex, queueIndex, *pQueue);
    }
}

void VKAPI_CALL HookedVkGetDeviceQueue2(
    VkDevice device,
    const VkDeviceQueueInfo2* pQueueInfo,
    VkQueue* pQueue) {
    g_orig_vk_get_device_queue2(device, pQueueInfo, pQueue);
    if (pQueueInfo != nullptr && pQueue != nullptr) {
        RecordDeviceQueue(device, pQueueInfo->queueFamilyIndex, pQueueInfo->queueIndex, *pQueue);
    }
}

VkResult VKAPI_CALL HookedVkCreateSwapchainKHR(
    VkDevice device,
    const VkSwapchainCreateInfoKHR* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkSwapchainKHR* pSwapchain) {
    return HandleVkCreateSwapchain(device, pCreateInfo, pAllocator, pSwapchain, g_orig_vk_create_swapchain);
}

void VKAPI_CALL HookedVkDestroySwapchainKHR(
    VkDevice device,
    VkSwapchainKHR swapchain,
    const VkAllocationCallbacks* pAllocator) {
    HandleVkDestroySwapchain(device, swapchain, pAllocator, g_orig_vk_destroy_swapchain);
}

VkResult VKAPI_CALL HookedVkQueuePresentKHR(
    VkQueue queue,
    const VkPresentInfoKHR* pPresentInfo) {
    return HandleVkQueuePresent(queue, pPresentInfo, g_orig_vk_queue_present);
}

VkResult VKAPI_CALL HookedIcdCreateSwapchainKHR(
    VkDevice device,
    const VkSwapchainCreateInfoKHR* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkSwapchainKHR* pSwapchain) {
    return HandleVkCreateSwapchain(device, pCreateInfo, pAllocator, pSwapchain, g_orig_icd_create_swapchain);
}

void VKAPI_CALL HookedIcdDestroySwapchainKHR(
    VkDevice device,
    VkSwapchainKHR swapchain,
    const VkAllocationCallbacks* pAllocator) {
    HandleVkDestroySwapchain(device, swapchain, pAllocator, g_orig_icd_destroy_swapchain);
}

VkResult VKAPI_CALL HookedIcdQueuePresentKHR(
    VkQueue queue,
    const VkPresentInfoKHR* pPresentInfo) {
    return HandleVkQueuePresent(queue, pPresentInfo, g_orig_icd_queue_present);
}

VkResult VKAPI_CALL DispatchVkCreateSwapchainKHR(
    VkDevice device,
    const VkSwapchainCreateInfoKHR* pCreateInfo,
    const VkAllocationCallbacks* pAllocator,
    VkSwapchainKHR* pSwapchain) {
    PFN_vkCreateSwapchainKHR orig_fn = g_orig_vk_create_swapchain;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto it = g_device_dispatch.find(device);
        if (it != g_device_dispatch.end() && it->second.create_swapchain != nullptr) {
            orig_fn = it->second.create_swapchain;
        }
    }
    return HandleVkCreateSwapchain(device, pCreateInfo, pAllocator, pSwapchain, orig_fn);
}

void VKAPI_CALL DispatchVkDestroySwapchainKHR(
    VkDevice device,
    VkSwapchainKHR swapchain,
    const VkAllocationCallbacks* pAllocator) {
    PFN_vkDestroySwapchainKHR orig_fn = g_orig_vk_destroy_swapchain;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto it = g_device_dispatch.find(device);
        if (it != g_device_dispatch.end() && it->second.destroy_swapchain != nullptr) {
            orig_fn = it->second.destroy_swapchain;
        }
    }
    HandleVkDestroySwapchain(device, swapchain, pAllocator, orig_fn);
}

VkResult VKAPI_CALL DispatchVkQueuePresentKHR(
    VkQueue queue,
    const VkPresentInfoKHR* pPresentInfo) {
    PFN_vkQueuePresentKHR orig_fn = g_orig_vk_queue_present;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        VkDevice device = VK_NULL_HANDLE;
        auto q_it = g_queue_to_device.find(queue);
        if (q_it != g_queue_to_device.end()) {
            device = q_it->second;
        } else if (pPresentInfo != nullptr &&
                   pPresentInfo->swapchainCount > 0 &&
                   pPresentInfo->pSwapchains != nullptr) {
            auto sc_it = g_swapchains.find(pPresentInfo->pSwapchains[0]);
            if (sc_it != g_swapchains.end()) {
                device = sc_it->second.device;
            }
        }
        if (device != VK_NULL_HANDLE) {
            auto d_it = g_device_dispatch.find(device);
            if (d_it != g_device_dispatch.end() && d_it->second.queue_present != nullptr) {
                orig_fn = d_it->second.queue_present;
            }
        }
    }
    return HandleVkQueuePresent(queue, pPresentInfo, orig_fn);
}

void VKAPI_CALL DispatchVkGetDeviceQueue(
    VkDevice device,
    uint32_t queueFamilyIndex,
    uint32_t queueIndex,
    VkQueue* pQueue) {
    PFN_vkGetDeviceQueue orig_fn = g_orig_vk_get_device_queue;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto it = g_device_dispatch.find(device);
        if (it != g_device_dispatch.end() && it->second.get_device_queue != nullptr) {
            orig_fn = it->second.get_device_queue;
        }
    }
    if (orig_fn != nullptr) {
        orig_fn(device, queueFamilyIndex, queueIndex, pQueue);
    }
    if (pQueue != nullptr) {
        RecordDeviceQueue(device, queueFamilyIndex, queueIndex, *pQueue);
    }
}

void VKAPI_CALL DispatchVkGetDeviceQueue2(
    VkDevice device,
    const VkDeviceQueueInfo2* pQueueInfo,
    VkQueue* pQueue) {
    PFN_vkGetDeviceQueue2 orig_fn = g_orig_vk_get_device_queue2;
    {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        auto it = g_device_dispatch.find(device);
        if (it != g_device_dispatch.end() && it->second.get_device_queue2 != nullptr) {
            orig_fn = it->second.get_device_queue2;
        }
    }
    if (orig_fn != nullptr) {
        orig_fn(device, pQueueInfo, pQueue);
    }
    if (pQueueInfo != nullptr && pQueue != nullptr) {
        RecordDeviceQueue(device, pQueueInfo->queueFamilyIndex, pQueueInfo->queueIndex, *pQueue);
    }
}

void VKAPI_CALL DispatchVkDestroyDevice(
    VkDevice device,
    const VkAllocationCallbacks* pAllocator) {
    PFN_vkDestroyDevice orig_fn = g_orig_vk_destroy_device;
    if (!g_in_internal_vk_create.load(std::memory_order_acquire)) {
        {
            std::lock_guard<std::mutex> lock(g_vk_track_mutex);
            auto d_it = g_device_dispatch.find(device);
            if (d_it != g_device_dispatch.end() && d_it->second.destroy_device != nullptr) {
                orig_fn = d_it->second.destroy_device;
            }
            g_devices.erase(device);
            for (auto it = g_swapchains.begin(); it != g_swapchains.end();) {
                if (it->second.device == device) {
                    it = g_swapchains.erase(it);
                } else {
                    ++it;
                }
            }
            for (auto q_it = g_queue_to_device.begin(); q_it != g_queue_to_device.end();) {
                if (q_it->second == device) {
                    q_it = g_queue_to_device.erase(q_it);
                } else {
                    ++q_it;
                }
            }
            g_device_dispatch.erase(device);
        }
        overlay::OnVulkanDeviceDestroying(device);
    }
    if (orig_fn != nullptr) {
        orig_fn(device, pAllocator);
    }
}

PFN_vkVoidFunction VKAPI_CALL HookedVkGetDeviceProcAddr(VkDevice device, const char* pName);

PFN_vkVoidFunction VKAPI_CALL HookedVkGetInstanceProcAddr(VkInstance instance, const char* pName) {
    PFN_vkVoidFunction fn = g_orig_vk_get_instance_proc_addr(instance, pName);
    if (fn == nullptr || pName == nullptr ||
        g_in_internal_vk_create.load(std::memory_order_acquire)) {
        return fn;
    }

    if (std::strcmp(pName, "vkGetInstanceProcAddr") == 0) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkGetInstanceProcAddr);
    }
    if (std::strcmp(pName, "vkGetDeviceProcAddr") == 0 && g_orig_vk_get_device_proc_addr != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkGetDeviceProcAddr);
    }
    if (std::strcmp(pName, "vkCreateInstance") == 0 && g_orig_vk_create_instance != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkCreateInstance);
    }
    if (std::strcmp(pName, "vkDestroyInstance") == 0 && g_orig_vk_destroy_instance != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkDestroyInstance);
    }
    if (std::strcmp(pName, "vkEnumeratePhysicalDevices") == 0 && g_orig_vk_enum_phys_devices != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkEnumeratePhysicalDevices);
    }
    if (std::strcmp(pName, "vkCreateWin32SurfaceKHR") == 0 && g_orig_vk_create_win32_surface != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkCreateWin32SurfaceKHR);
    }
    if (std::strcmp(pName, "vkDestroySurfaceKHR") == 0 && g_orig_vk_destroy_surface != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkDestroySurfaceKHR);
    }
    if (std::strcmp(pName, "vkCreateDevice") == 0 && g_orig_vk_create_device != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkCreateDevice);
    }
    if (std::strcmp(pName, "vkDestroyDevice") == 0 && g_orig_vk_destroy_device != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkDestroyDevice);
    }
    if (std::strcmp(pName, "vkGetDeviceQueue") == 0 && g_orig_vk_get_device_queue != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkGetDeviceQueue);
    }
    if (std::strcmp(pName, "vkGetDeviceQueue2") == 0 && g_orig_vk_get_device_queue2 != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkGetDeviceQueue2);
    }
    if (std::strcmp(pName, "vkCreateSwapchainKHR") == 0 && g_orig_vk_create_swapchain != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkCreateSwapchainKHR);
    }
    if (std::strcmp(pName, "vkDestroySwapchainKHR") == 0 && g_orig_vk_destroy_swapchain != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkDestroySwapchainKHR);
    }
    if (std::strcmp(pName, "vkQueuePresentKHR") == 0 && g_orig_vk_queue_present != nullptr) {
        return reinterpret_cast<PFN_vkVoidFunction>(&HookedVkQueuePresentKHR);
    }

    return fn;
}

PFN_vkVoidFunction VKAPI_CALL HookedVkGetDeviceProcAddr(VkDevice device, const char* pName) {
    PFN_vkVoidFunction fn = g_orig_vk_get_device_proc_addr(device, pName);
    if (fn == nullptr || pName == nullptr || device == VK_NULL_HANDLE ||
        g_in_internal_vk_create.load(std::memory_order_acquire)) {
        return fn;
    }

    if (std::strcmp(pName, "vkQueuePresentKHR") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].queue_present = reinterpret_cast<PFN_vkQueuePresentKHR>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkQueuePresentKHR);
    }
    if (std::strcmp(pName, "vkCreateSwapchainKHR") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].create_swapchain = reinterpret_cast<PFN_vkCreateSwapchainKHR>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkCreateSwapchainKHR);
    }
    if (std::strcmp(pName, "vkDestroySwapchainKHR") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].destroy_swapchain = reinterpret_cast<PFN_vkDestroySwapchainKHR>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkDestroySwapchainKHR);
    }
    if (std::strcmp(pName, "vkGetDeviceQueue") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].get_device_queue = reinterpret_cast<PFN_vkGetDeviceQueue>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkGetDeviceQueue);
    }
    if (std::strcmp(pName, "vkGetDeviceQueue2") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].get_device_queue2 = reinterpret_cast<PFN_vkGetDeviceQueue2>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkGetDeviceQueue2);
    }
    if (std::strcmp(pName, "vkDestroyDevice") == 0) {
        std::lock_guard<std::mutex> lock(g_vk_track_mutex);
        g_device_dispatch[device].destroy_device = reinterpret_cast<PFN_vkDestroyDevice>(fn);
        return reinterpret_cast<PFN_vkVoidFunction>(&DispatchVkDestroyDevice);
    }

    return fn;
}

struct IcdProbeAddresses {
    void* icd_queue_present = nullptr;
    void* icd_create_swapchain = nullptr;
    void* icd_destroy_swapchain = nullptr;
};

void ProbeDummyVulkanIcd(HMODULE vulkan_mod, IcdProbeAddresses& out) {
    out = {};
    if (vulkan_mod == nullptr) {
        return;
    }

    auto raw_create_instance = reinterpret_cast<PFN_vkCreateInstance>(GetProcAddress(vulkan_mod, "vkCreateInstance"));
    auto raw_destroy_instance = reinterpret_cast<PFN_vkDestroyInstance>(GetProcAddress(vulkan_mod, "vkDestroyInstance"));
    auto raw_enum_phys = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(GetProcAddress(vulkan_mod, "vkEnumeratePhysicalDevices"));
    auto raw_get_qfp = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(
        GetProcAddress(vulkan_mod, "vkGetPhysicalDeviceQueueFamilyProperties"));
    auto raw_create_device = reinterpret_cast<PFN_vkCreateDevice>(GetProcAddress(vulkan_mod, "vkCreateDevice"));
    auto raw_destroy_device = reinterpret_cast<PFN_vkDestroyDevice>(GetProcAddress(vulkan_mod, "vkDestroyDevice"));
    auto raw_get_device_proc = reinterpret_cast<PFN_vkGetDeviceProcAddr>(GetProcAddress(vulkan_mod, "vkGetDeviceProcAddr"));

    if (raw_create_instance == nullptr ||
        raw_destroy_instance == nullptr ||
        raw_enum_phys == nullptr ||
        raw_get_qfp == nullptr ||
        raw_create_device == nullptr ||
        raw_destroy_device == nullptr ||
        raw_get_device_proc == nullptr) {
        return;
    }

    ScopedInternalVkCreate internal_guard;

    VkApplicationInfo app_info{};
    app_info.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
    app_info.pApplicationName = "ConsoleModeProIcdProbe";
    app_info.applicationVersion = 1;
    app_info.apiVersion = VK_API_VERSION_1_0;

    const char* inst_exts[] = { VK_KHR_SURFACE_EXTENSION_NAME, VK_KHR_WIN32_SURFACE_EXTENSION_NAME };
    VkInstanceCreateInfo inst_info{};
    inst_info.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    inst_info.pApplicationInfo = &app_info;
    inst_info.enabledExtensionCount = 2;
    inst_info.ppEnabledExtensionNames = inst_exts;

    VkInstance dummy_instance = VK_NULL_HANDLE;
    if (raw_create_instance(&inst_info, nullptr, &dummy_instance) != VK_SUCCESS || dummy_instance == VK_NULL_HANDLE) {
        return;
    }

    uint32_t phys_count = 0;
    if (raw_enum_phys(dummy_instance, &phys_count, nullptr) == VK_SUCCESS && phys_count > 0) {
        std::vector<VkPhysicalDevice> phys_devs(phys_count, VK_NULL_HANDLE);
        const VkResult enum_res = raw_enum_phys(dummy_instance, &phys_count, phys_devs.data());
        if ((enum_res == VK_SUCCESS || enum_res == VK_INCOMPLETE) && phys_count > 0) {
            const uint32_t clamped_count = std::min(phys_count, static_cast<uint32_t>(phys_devs.size()));
            VkPhysicalDevice chosen_phys = VK_NULL_HANDLE;
            uint32_t chosen_family = 0;

            for (uint32_t p = 0; p < clamped_count && chosen_phys == VK_NULL_HANDLE; ++p) {
                if (phys_devs[p] == VK_NULL_HANDLE) {
                    continue;
                }
                uint32_t q_count = 0;
                raw_get_qfp(phys_devs[p], &q_count, nullptr);
                if (q_count == 0) {
                    continue;
                }
                std::vector<VkQueueFamilyProperties> qprops(q_count);
                raw_get_qfp(phys_devs[p], &q_count, qprops.data());
                for (uint32_t q = 0; q < q_count; ++q) {
                    if ((qprops[q].queueFlags & VK_QUEUE_GRAPHICS_BIT) != 0u) {
                        chosen_phys = phys_devs[p];
                        chosen_family = q;
                        break;
                    }
                }
            }

            if (chosen_phys != VK_NULL_HANDLE) {
                const float queue_priority = 1.0f;
                VkDeviceQueueCreateInfo q_info{};
                q_info.sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO;
                q_info.queueFamilyIndex = chosen_family;
                q_info.queueCount = 1;
                q_info.pQueuePriorities = &queue_priority;

                const char* dev_exts[] = { VK_KHR_SWAPCHAIN_EXTENSION_NAME };
                VkDeviceCreateInfo dev_info{};
                dev_info.sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO;
                dev_info.queueCreateInfoCount = 1;
                dev_info.pQueueCreateInfos = &q_info;
                dev_info.enabledExtensionCount = 1;
                dev_info.ppEnabledExtensionNames = dev_exts;

                VkDevice dummy_dev = VK_NULL_HANDLE;
                if (raw_create_device(chosen_phys, &dev_info, nullptr, &dummy_dev) == VK_SUCCESS &&
                    dummy_dev != VK_NULL_HANDLE) {
                    out.icd_queue_present = reinterpret_cast<void*>(raw_get_device_proc(dummy_dev, "vkQueuePresentKHR"));
                    out.icd_create_swapchain = reinterpret_cast<void*>(raw_get_device_proc(dummy_dev, "vkCreateSwapchainKHR"));
                    out.icd_destroy_swapchain = reinterpret_cast<void*>(raw_get_device_proc(dummy_dev, "vkDestroySwapchainKHR"));
                    raw_destroy_device(dummy_dev, nullptr);
                }
            }
        }
    }

    raw_destroy_instance(dummy_instance, nullptr);
}

} // namespace

bool TryInstall() {
    if (g_hooked.load(std::memory_order_acquire)) {
        return true;
    }

    std::lock_guard<std::mutex> lock(g_vk_hook_mutex);
    if (g_hooked.load(std::memory_order_acquire)) {
        return true;
    }

    // Never call LoadLibraryW here: only hook Vulkan if the game already loaded vulkan-1.dll.
    HMODULE vulkan_mod = GetModuleHandleW(L"vulkan-1.dll");
    if (vulkan_mod == nullptr) {
        return false;
    }

    void* queue_present_addr = reinterpret_cast<void*>(GetProcAddress(vulkan_mod, "vkQueuePresentKHR"));
    if (queue_present_addr == nullptr) {
        return false;
    }

    g_loader_queue_present_addr = queue_present_addr;
    g_loader_create_swapchain_addr = reinterpret_cast<void*>(GetProcAddress(vulkan_mod, "vkCreateSwapchainKHR"));
    g_loader_destroy_swapchain_addr = reinterpret_cast<void*>(GetProcAddress(vulkan_mod, "vkDestroySwapchainKHR"));

    IcdProbeAddresses icd{};
    ProbeDummyVulkanIcd(vulkan_mod, icd);

    if (!hook_runtime::CreateAndEnableHook(
            queue_present_addr,
            reinterpret_cast<void*>(&HookedVkQueuePresentKHR),
            reinterpret_cast<void**>(&g_orig_vk_queue_present))) {
        return false;
    }

    if (icd.icd_queue_present != nullptr && icd.icd_queue_present != queue_present_addr) {
        hook_runtime::CreateAndEnableHook(
            icd.icd_queue_present,
            reinterpret_cast<void*>(&HookedIcdQueuePresentKHR),
            reinterpret_cast<void**>(&g_orig_icd_queue_present));
    }

    if (icd.icd_create_swapchain != nullptr && icd.icd_create_swapchain != g_loader_create_swapchain_addr) {
        hook_runtime::CreateAndEnableHook(
            icd.icd_create_swapchain,
            reinterpret_cast<void*>(&HookedIcdCreateSwapchainKHR),
            reinterpret_cast<void**>(&g_orig_icd_create_swapchain));
    }

    if (icd.icd_destroy_swapchain != nullptr && icd.icd_destroy_swapchain != g_loader_destroy_swapchain_addr) {
        hook_runtime::CreateAndEnableHook(
            icd.icd_destroy_swapchain,
            reinterpret_cast<void*>(&HookedIcdDestroySwapchainKHR),
            reinterpret_cast<void**>(&g_orig_icd_destroy_swapchain));
    }

    auto hook_export = [vulkan_mod](const char* name, void* detour, void** orig) {
        void* addr = reinterpret_cast<void*>(GetProcAddress(vulkan_mod, name));
        if (addr != nullptr) {
            hook_runtime::CreateAndEnableHook(addr, detour, orig);
        }
    };

    hook_export("vkCreateInstance", reinterpret_cast<void*>(&HookedVkCreateInstance), reinterpret_cast<void**>(&g_orig_vk_create_instance));
    hook_export("vkDestroyInstance", reinterpret_cast<void*>(&HookedVkDestroyInstance), reinterpret_cast<void**>(&g_orig_vk_destroy_instance));
    hook_export("vkEnumeratePhysicalDevices", reinterpret_cast<void*>(&HookedVkEnumeratePhysicalDevices), reinterpret_cast<void**>(&g_orig_vk_enum_phys_devices));
    hook_export("vkCreateWin32SurfaceKHR", reinterpret_cast<void*>(&HookedVkCreateWin32SurfaceKHR), reinterpret_cast<void**>(&g_orig_vk_create_win32_surface));
    hook_export("vkDestroySurfaceKHR", reinterpret_cast<void*>(&HookedVkDestroySurfaceKHR), reinterpret_cast<void**>(&g_orig_vk_destroy_surface));
    hook_export("vkCreateDevice", reinterpret_cast<void*>(&HookedVkCreateDevice), reinterpret_cast<void**>(&g_orig_vk_create_device));
    hook_export("vkDestroyDevice", reinterpret_cast<void*>(&HookedVkDestroyDevice), reinterpret_cast<void**>(&g_orig_vk_destroy_device));
    hook_export("vkGetDeviceQueue", reinterpret_cast<void*>(&HookedVkGetDeviceQueue), reinterpret_cast<void**>(&g_orig_vk_get_device_queue));
    hook_export("vkGetDeviceQueue2", reinterpret_cast<void*>(&HookedVkGetDeviceQueue2), reinterpret_cast<void**>(&g_orig_vk_get_device_queue2));
    hook_export("vkCreateSwapchainKHR", reinterpret_cast<void*>(&HookedVkCreateSwapchainKHR), reinterpret_cast<void**>(&g_orig_vk_create_swapchain));
    hook_export("vkDestroySwapchainKHR", reinterpret_cast<void*>(&HookedVkDestroySwapchainKHR), reinterpret_cast<void**>(&g_orig_vk_destroy_swapchain));
    hook_export("vkGetInstanceProcAddr", reinterpret_cast<void*>(&HookedVkGetInstanceProcAddr), reinterpret_cast<void**>(&g_orig_vk_get_instance_proc_addr));
    hook_export("vkGetDeviceProcAddr", reinterpret_cast<void*>(&HookedVkGetDeviceProcAddr), reinterpret_cast<void**>(&g_orig_vk_get_device_proc_addr));

    g_hooked.store(true, std::memory_order_release);
    return true;
}

bool IsHooked() {
    return g_hooked.load(std::memory_order_acquire);
}

void Shutdown() {
    {
        std::lock_guard<std::mutex> lock(g_vk_hook_mutex);
        g_hooked.store(false, std::memory_order_release);
    }

    std::lock_guard<std::mutex> track_lock(g_vk_track_mutex);
    g_instances.clear();
    g_physical_devices.clear();
    g_surfaces.clear();
    g_devices.clear();
    g_swapchains.clear();
    g_device_dispatch.clear();
    g_queue_to_device.clear();
}

} // namespace consolemode::vulkan_hook
