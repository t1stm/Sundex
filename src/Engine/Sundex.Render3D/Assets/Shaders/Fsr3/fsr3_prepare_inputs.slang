// FSR 3.1 pass: dilates depth and motion vectors and writes this frame's luma.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_INPUT_MOTION_VECTORS                      2
#define FSR3UPSCALER_BIND_SRV_INPUT_DEPTH                               3
#define FSR3UPSCALER_BIND_SRV_INPUT_COLOR                               4
#define FSR3UPSCALER_BIND_UAV_DILATED_MOTION_VECTORS                    5
#define FSR3UPSCALER_BIND_UAV_DILATED_DEPTH                             6
#define FSR3UPSCALER_BIND_UAV_RECONSTRUCTED_PREV_NEAREST_DEPTH          7
#define FSR3UPSCALER_BIND_UAV_FARTHEST_DEPTH                            8
#define FSR3UPSCALER_BIND_UAV_CURRENT_LUMA                              9
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                               10
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_prepare_inputs.h"

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    PrepareInputs(FfxInt32x2(tid.xy));
}
