// FSR 3.1 pass: Measures how much each pixel's luma flickers over recent frames.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_INPUT_EXPOSURE                        2
#define FSR3UPSCALER_BIND_SRV_DILATED_REACTIVE_MASKS                3
#define FSR3UPSCALER_BIND_SRV_DILATED_MOTION_VECTORS                4
#define FSR3UPSCALER_BIND_SRV_FRAME_INFO                            5
#define FSR3UPSCALER_BIND_SRV_LUMA_HISTORY                          6
#define FSR3UPSCALER_BIND_SRV_FARTHEST_DEPTH_MIP1                   7
#define FSR3UPSCALER_BIND_SRV_CURRENT_LUMA                          8
#define FSR3UPSCALER_BIND_UAV_LUMA_HISTORY                          9
#define FSR3UPSCALER_BIND_UAV_LUMA_INSTABILITY                      10
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                           11
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_sample.h"
#include "fsr3upscaler/ffx_fsr3upscaler_luma_instability.h"

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    LumaInstability(FfxInt32x2(tid.xy));
}
