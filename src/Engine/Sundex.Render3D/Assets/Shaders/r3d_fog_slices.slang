// How the fog volume's slices (volumetric_fog) divide the view depth.
module r3d_fog_slices;

public static const uint FogSlices = 64u;
public static const float FogReach = 160.0; // view depth in meters where the last slice ends
static const float FogNearScale = 4.0; // slices are about even up to this depth, then grow with the distance

public float FogSliceDepth(float slice)
{
    return FogNearScale * (pow(FogReach / FogNearScale + 1.0, slice / float(FogSlices)) - 1.0);
}

public float FogSliceOf(float viewDepth)
{
    return log(max(viewDepth, 0.0) / FogNearScale + 1.0) / log(FogReach / FogNearScale + 1.0) * float(FogSlices);
}
