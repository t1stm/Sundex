// FSR 3.1 pass: Turns the shading change pyramid into a half-size shading change mask.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_SPD_MIPS                              2
#define FSR3UPSCALER_BIND_UAV_SHADING_CHANGE                        3
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                           4
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_shading_change.h"

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    ShadingChange(FfxInt32x2(tid.xy));
}
