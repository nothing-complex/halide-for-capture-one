#pragma once

#include <memory>
#include <string>

#include "SpektraRenderer.h"

namespace spektrafilm {

using VulkanPassDiagnostics = RendererPassDiagnostics;
using VulkanRenderDiagnostics = RendererDiagnostics;

struct VulkanMemoryBudget {
  uint64_t bytes = 0;
  bool dynamic = false;
  uint64_t reclaimableBytes = 0;
  uint32_t heapIndex = UINT32_MAX;
  uint64_t heapCapacityBytes = 0;
  uint64_t heapBudgetBytes = 0;
  uint64_t heapUsageBytes = 0;
  uint64_t retainedBytes = 0;
};

struct VulkanTileMemoryPlan {
  uint64_t sourceBytes = 0;
  uint64_t scratchBytes = 0;
};

class VulkanRenderer final : public Renderer {
public:
  VulkanRenderer();
  ~VulkanRenderer() override;

  VulkanRenderer(const VulkanRenderer &) = delete;
  VulkanRenderer &operator=(const VulkanRenderer &) = delete;

  bool isAvailable() const override;
  const VulkanRenderDiagnostics &lastDiagnostics() const override;
  const std::string &lastError() const override;
  void releaseTransientResources() override;
  VulkanMemoryBudget availableDeviceLocalMemory() const;
  static uint32_t productionGrainBytesPerPixel(uint32_t width, uint32_t height, const RenderParams &params);
  static VulkanTileMemoryPlan tiledMemoryPlan(uint32_t width, uint32_t height, const RenderParams &params,
                                              bool mayUsePackedDisplay, bool regional);
  std::string deviceIdentifier() const;
  using CancellationProbe = bool (*)(const void *) noexcept;
  void setCancellationProbe(CancellationProbe probe, const void *context);

  bool render(
    const ImageView &source,
    const MutableImageView &destination,
    const RenderWindow &window,
    const RenderParams &params,
    double time
  ) override;
  bool render(
    const ImageView &source,
    const MutableImageView &destination,
    const RenderWindow &window,
    const RenderParams &params,
    double time,
    uint64_t alternateSourceRevision,
    bool reuseDeviceSource = true,
    const RenderWindow *outputRegion = nullptr
  );

private:
  struct Impl;
  std::unique_ptr<Impl> impl_;
  VulkanRenderDiagnostics lastRenderDiagnostics_;
  std::string lastRenderError_;
};

} // namespace spektrafilm
