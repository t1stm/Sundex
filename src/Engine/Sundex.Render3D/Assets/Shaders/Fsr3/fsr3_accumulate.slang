// FSR 3.1 pass: Reprojects history and blends this frame in, at output size.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_INPUT_EXPOSURE                        2
#define FSR3UPSCALER_BIND_SRV_DILATED_REACTIVE_MASKS                3
#define FSR3UPSCALER_BIND_SRV_DILATED_MOTION_VECTORS                4
#define FSR3UPSCALER_BIND_SRV_INTERNAL_UPSCALED                     5
#define FSR3UPSCALER_BIND_SRV_FARTHEST_DEPTH_MIP1                   7
#define FSR3UPSCALER_BIND_SRV_CURRENT_LUMA                          8
#define FSR3UPSCALER_BIND_SRV_LUMA_INSTABILITY                      9
#define FSR3UPSCALER_BIND_SRV_INPUT_COLOR                           10
#define FSR3UPSCALER_BIND_UAV_INTERNAL_UPSCALED                     11
#define FSR3UPSCALER_BIND_UAV_UPSCALED_OUTPUT                       12
#define FSR3UPSCALER_BIND_UAV_NEW_LOCKS                             13
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                           14
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_sample.h"
#include "fsr3upscaler/ffx_fsr3upscaler_upsample.h"
#include "fsr3upscaler/ffx_fsr3upscaler_reproject.h"
#include "fsr3upscaler/ffx_fsr3upscaler_accumulate.h"

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    Accumulate(FfxInt32x2(tid.xy));
}
