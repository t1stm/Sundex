// FSR 3.1 pass: Builds the pyramid of luma change between this frame and the last.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_CURRENT_LUMA                          2
#define FSR3UPSCALER_BIND_SRV_PREVIOUS_LUMA                         3
#define FSR3UPSCALER_BIND_SRV_DILATED_MOTION_VECTORS                4
#define FSR3UPSCALER_BIND_SRV_INPUT_EXPOSURE                        5
#define FSR3UPSCALER_BIND_UAV_SPD_GLOBAL_ATOMIC                     6
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_0                      7
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_1                      8
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_2                      9
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_3                      10
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_4                      11
#define FSR3UPSCALER_BIND_UAV_SPD_MIPS_LEVEL_5                      12
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER                           13
#define FSR3UPSCALER_BIND_CB_SPD                                    14
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_common.h"
#include "fsr3upscaler/ffx_fsr3upscaler_shading_change_pyramid.h"

[shader("compute")]
[numthreads(256, 1, 1)]
void computeMain(uint3 group : SV_GroupID, uint index : SV_GroupIndex)
{
    ComputeShadingChangePyramid(group, index);
}
