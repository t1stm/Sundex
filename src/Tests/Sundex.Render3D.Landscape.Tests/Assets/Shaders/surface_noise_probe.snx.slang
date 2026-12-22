import surface_noise;
import water_common;

[[vk::binding(0, 0)]] RWStructuredBuffer<float4> Errors;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> WaterErrors;

// How far the layers that are extended from one point are from the same layers computed at the other point.
[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    static const int Period = 12;
    float2 p = (hashPair(int2(id.x, 3)) - 0.5) * 400.0;
    float2 offset = (hashPair(int2(id.x, 5)) - 0.5) * 0.02;
    float2 far = offset * 40.0;

    DomainWarp warp = DomainWarp::at(p, 2u, 0.0, Period);
    FeaturePoints points = FeaturePoints::around(p, Period);
    float4 error;
    error.x = extend(surfacePerlinSlope(p, Period), offset) - surfacePerlin(p + offset, Period);
    error.y = length(warp.Shift + mul(warp.Slope, offset) - DomainWarp::at(p + offset, 2u, 0.0, Period).Shift);
    // Past 0.6 cells nothing reads the distance.
    error.z = min(points.nearest(far), 0.6) - min(FeaturePoints::around(p + far, Period).nearest(0.0), 0.6);
    error.w = min(points.nearestSquare(far), 0.76) - min(FeaturePoints::around(p + far, Period).nearestSquare(0.0), 0.76);
    Errors[id.x] = abs(error);

    p *= 0.05; // farther out, waterHash21 can round differently from one call to the next
    static const float Step = 0.01;
    float2 difference = float2(waterFbm3(p + float2(Step, 0.0)) - waterFbm3(p - float2(Step, 0.0)),
        waterFbm3(p + float2(0.0, Step)) - waterFbm3(p - float2(0.0, Step))) / (2.0 * Step);
    WaterErrors[id.x] = length(waterFbm3Slope(p) - difference);
}
