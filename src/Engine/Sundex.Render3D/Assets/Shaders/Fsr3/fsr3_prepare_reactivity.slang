// FSR 3.1 pass: Dilates the reactive mask and finds disocclusions and new locks.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_RECONSTRUCTED_PREV_NEAREST_DEPTH              2
#define FSR3UPSCALER_BIND_SRV_DILATED_MOTION_VECTORS                        3
#define FSR3UPSCALER_BIND_SRV_DILATED_DEPTH                                 4
#define FSR3UPSCALER_BIND_SRV_REACTIVE_MASK                                 5
#define FSR3UPSCALER_BIND_SRV_TRANSPARENCY_AND_COMPOSITION_MASK             6
#define FSR3UPSCALER_BIND_SRV_ACCUMULATION                                  7
#define FSR3UPSCALER_BIND_SRV_SHADING_CHANGE                                8
#define FSR3UPSCALER_BIND_SRV_CURRENT_LUMA                                  9
#define FSR3UPSCALER_BIND_SRV_INPUT_EXPOSURE                                10
#define FSR3UPSCALER_BIND_UAV_DILATED_REACTIVE_MASKS                        11
#define FSR3UPSCALER_BIND_UAV_NEW_LOCKS                                     12
#define FSR3UPSCALER_BIND_UAV_ACCUMULATION                                  13
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                                   14
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_sample.h"
#include "fsr3upscaler/ffx_fsr3upscaler_prepare_reactivity.h"

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    PrepareReactivity(FfxInt32x2(tid.xy));
}
