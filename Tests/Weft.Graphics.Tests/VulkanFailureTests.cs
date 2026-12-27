using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Graphics.Vulkan;
using Weft.Native.Vulkan;
using Xunit;

namespace Weft.Graphics.Tests;

/// <summary>What happens when Vulkan refuses a call that seldom fails: a device of an instance whose device functions are looked up here, so that one of them can be replaced.</summary>
public sealed unsafe class VulkanFailureTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static delegate* unmanaged[Cdecl]<VkDevice, byte*, delegate* unmanaged[Cdecl]<void>> s_lookUp;
    private static string? s_replaced;
    private static VkResult s_result;
    private static bool s_fail;

    private static delegate* unmanaged[Cdecl]<VkQueue, uint, VkSubmitInfo2*, VkFence, VkResult> s_submit;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static delegate* unmanaged[Cdecl]<void> LookUp(VkDevice device, byte* name)
    {
        delegate* unmanaged[Cdecl]<void> found = s_lookUp(device, name);
        if (Marshal.PtrToStringUTF8((nint)name) != s_replaced)
        {
            return found;
        }

        if (s_replaced == "vkCreateCommandPool")
        {
            return (delegate* unmanaged[Cdecl]<void>)(delegate* unmanaged[Cdecl]<VkDevice, VkCommandPoolCreateInfo*, VkAllocationCallbacks*, VkCommandPool*, VkResult>)&CreateCommandPool;
        }

        s_submit = (delegate* unmanaged[Cdecl]<VkQueue, uint, VkSubmitInfo2*, VkFence, VkResult>)found;
        return (delegate* unmanaged[Cdecl]<void>)(delegate* unmanaged[Cdecl]<VkQueue, uint, VkSubmitInfo2*, VkFence, VkResult>)&QueueSubmit;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static VkResult QueueSubmit(VkQueue queue, uint count, VkSubmitInfo2* submits, VkFence fence) => s_fail ? s_result : s_submit(queue, count, submits, fence);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static VkResult CreateCommandPool(VkDevice device, VkCommandPoolCreateInfo* info, VkAllocationCallbacks* callbacks, VkCommandPool* pool) => s_result;

    /// <summary>An instance whose devices get <paramref name="function"/> from here.</summary>
    private static VulkanInstance InstanceReplacing(string function, VkResult result)
    {
        VulkanInstance instance = VulkanInstance.Create(new VulkanInstanceOptions());
        s_lookUp = instance.Commands.GetDeviceProcAddr;
        (s_replaced, s_result, s_fail) = (function, result, false);
        typeof(VkInstanceCommands).GetField(nameof(VkInstanceCommands.GetDeviceProcAddr), BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(instance.Commands, (nint)(delegate* unmanaged[Cdecl]<VkDevice, byte*, delegate* unmanaged[Cdecl]<void>>)&LookUp);
        return instance;
    }

    private static delegate* unmanaged[Cdecl]<VkPhysicalDevice, VkPhysicalDeviceFeatures2*, void> s_features;
    private static delegate*<ref VkPhysicalDeviceFeatures, void> s_without;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Features(VkPhysicalDevice device, VkPhysicalDeviceFeatures2* features)
    {
        s_features(device, features);
        s_without(ref features->Features);
    }

    private static void WithoutInt64(ref VkPhysicalDeviceFeatures features) => features.ShaderInt64 = 0;

    private static void WithoutExtendedFormats(ref VkPhysicalDeviceFeatures features) => features.ShaderStorageImageExtendedFormats = 0;

    private static void WithoutFormatlessReads(ref VkPhysicalDeviceFeatures features) => features.ShaderStorageImageReadWithoutFormat = 0;

    private static VulkanInstance InstanceOfGpusWithout(delegate*<ref VkPhysicalDeviceFeatures, void> without)
    {
        VulkanInstance instance = VulkanInstance.Create(new VulkanInstanceOptions());
        s_features = instance.Commands.GetPhysicalDeviceFeatures2;
        s_without = without;
        typeof(VkInstanceCommands).GetField(nameof(VkInstanceCommands.GetPhysicalDeviceFeatures2), BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(instance.Commands, (nint)(delegate* unmanaged[Cdecl]<VkPhysicalDevice, VkPhysicalDeviceFeatures2*, void>)&Features);
        return instance;
    }

    [Fact]
    public void AGpuWithoutWhatTheShadersUseIsRefusedWithTheReason()
    {
        RequireVulkan();
        using (VulkanInstance instance = InstanceOfGpusWithout(&WithoutInt64))
        {
            Assert.All(VulkanDevice.EnumeratePhysicalDevices(instance), gpu => Assert.Contains("shaderInt64", gpu.Reasons));
        }

        using (VulkanInstance instance = InstanceOfGpusWithout(&WithoutExtendedFormats))
        {
            Assert.All(VulkanDevice.EnumeratePhysicalDevices(instance), gpu => Assert.Contains("shaderStorageImageExtendedFormats", gpu.Reasons));
        }
    }

    [Fact]
    public void AGpuThatCannotRunThePathTracerHasNoRayTracing()
    {
        RequireVulkan();
        using VulkanInstance instance = InstanceOfGpusWithout(&WithoutFormatlessReads);
        using VulkanDevice device = VulkanDevice.Create(instance);
        Assert.False(device.SupportsRayQuery);
    }

    [Fact]
    public void ADeviceThatCannotBeSetUpLeavesTheInstanceToItsCaller()
    {
        RequireVulkan();
        VulkanInstance instance = InstanceReplacing("vkCreateCommandPool", VkResult.ErrorOutOfHostMemory);
        VulkanException e = Assert.Throws<VulkanException>(() => VulkanDevice.Create(instance, ownsInstance: true, new GraphicsDeviceOptions()));
        Assert.Equal(VkResult.ErrorOutOfHostMemory, e.Result);
        Assert.NotEmpty(VulkanDevice.EnumeratePhysicalDevices(instance)); // still alive
        instance.Dispose();
        instance.Dispose();
    }

    [Theory]
    [InlineData(VkResult.ErrorOutOfHostMemory)]
    [InlineData(VkResult.ErrorDeviceLost)]
    public void AFrameThatCannotBeSubmittedIsNotWaitedFor(VkResult result)
    {
        RequireVulkan();
        using VulkanInstance instance = InstanceReplacing("vkQueueSubmit2", result);
        using VulkanDevice device = VulkanDevice.Create(instance);
        VulkanException e = Assert.Throws<VulkanException>(() =>
        {
            using FrameLoop loop = device.CreateFrameLoop();
            loop.EndFrame(loop.BeginFrame()!);
            s_fail = true;
            loop.EndFrame(loop.BeginFrame()!);
        });
        Assert.Equal(result, e.Result);
        Assert.Empty(device.TakeValidationErrors());
    }
}
