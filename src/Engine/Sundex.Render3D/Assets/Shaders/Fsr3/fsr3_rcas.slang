// FSR 3.1 pass: Sharpens the upscaled frame with robust contrast-adaptive sharpening.
#include "fsr3_options.h"
// Bindings start at 2: Sundex reserves 0 and 1.
#define FSR3UPSCALER_BIND_SRV_INPUT_EXPOSURE        2
#define FSR3UPSCALER_BIND_SRV_RCAS_INPUT            3
#define FSR3UPSCALER_BIND_UAV_UPSCALED_OUTPUT       4
#define FSR3UPSCALER_BIND_CB_FSR3UPSCALER           5
#define FSR3UPSCALER_BIND_CB_RCAS                   6
#include "fsr3upscaler/ffx_fsr3upscaler_callbacks_sundex.h"
#include "fsr3upscaler/ffx_fsr3upscaler_rcas.h"

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 local : SV_GroupThreadID, uint3 group : SV_GroupID, uint3 tid : SV_DispatchThreadID)
{
    RCAS(local, group, tid);
}
