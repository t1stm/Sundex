# D8 whole-frame GPU tuning

Whole-frame GPU timings measured on Sponza (`Assets3D/cooked/Sponza`) at 1280 × 720 using `VkRenderGraph` graphics-queue, async-compute-queue, and parallel-batch timestamp spans (`IGraphicsDevice.LastFrameGpuMs` and `LastPassTimings`).

## Setup

- GPU: AMD Radeon RX 9070 XT (RADV GFX1201), Vulkan 1.4.363
- Scene: cooked Sponza, 10 warm-up frames + 30 measured frames per configuration
- Test: `Render3DParallelTuningTests.ReferenceRenderer3D_Sponza_WholeFrameTimings_AsyncAndParallelMatrix`

## Whole-frame GPU timings (ms)

| Mode | Frame p50 | Frame p95 | Shadows p50 |
| --- | ---: | ---: | ---: |
| Sequential (`UseAsyncCompute=false`, `UseParallelShadows=false`) | 1.550 | 1.737 | 0.501 |
| Async compute (`UseAsyncCompute=true`, `UseParallelShadows=false`) | 2.157 | 2.409 | 0.671 |
| Parallel shadows (`UseAsyncCompute=false`, `UseParallelShadows=true`) | 2.180 | 2.437 | 0.680 |
| Async compute + parallel shadows (`UseAsyncCompute=true`, `UseParallelShadows=true`) | 2.171 | 2.397 | 0.683 |

## Notes

- All four configurations pass `SUNDEX_VULKAN_VALIDATION=sync` with zero validation errors.
- `ClusterLights` on `PassQueue.AsyncCompute` and `ShadowCascades (parallel ×4)` on `GpuPassQueue.ParallelBatch` both emit non-zero queue-tagged timestamps in `LastPassTimings`, and `LastFrameGpuMs` spans from first to last frame timestamp across graphics and compute queues.
