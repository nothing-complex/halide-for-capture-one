using System;

// WaitingForGpu is emitted by the controller before it sends a worker request.
internal enum RendererStage : byte { WaitingForGpu = 0, SourceAccepted = 1, Preparing, Vulkan, Verifying, Sending }

internal static class RendererProtocol
{
    internal const int Version = 2;
    internal const int ReplyHeaderBytes = 16;
    internal const int Canceled = 3;
    internal const int Progress = 4;
    internal const int DeviceLost = 5;

    // These are the worker's existing admission messages and Vulkan result
    // names. Keep the on-wire rejection code compatible with older clients.
    internal static bool IsRenderMemoryRefusal(string message) =>
        message.StartsWith("This frame needs more GPU memory for the source buffers.", StringComparison.Ordinal)
        || message.StartsWith("Grain Synthesis needs more GPU memory for this full frame.", StringComparison.Ordinal)
        || message.Contains("VK_ERROR_OUT_OF_DEVICE_MEMORY", StringComparison.Ordinal)
        || message.Contains("VK_ERROR_OUT_OF_HOST_MEMORY", StringComparison.Ordinal);
}
