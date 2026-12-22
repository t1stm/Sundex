[[vk::binding(0, 0)]] RWStructuredBuffer<float4> Results;
[[vk::binding(17, 0)]] Sampler2D FirstSurface; // height in the third channel
[[vk::binding(19, 0)]] Sampler2D SecondSurface;

float heightAt(Sampler2D map, uint2 texel, uint2 size)
{
    return map.SampleLevel((float2(texel) + 0.5) / float2(size), 0.0).z;
}

// The mean step in height across the line before a column (or a row) of the tile. Line 0 is the tile's edge.
float stepAcross(Sampler2D map, uint2 size, uint column, bool isRow, inout float2 range)
{
    uint count = isRow ? size.x : size.y;
    uint across = isRow ? size.y : size.x;
    float sum = 0.0;
    for (uint i = 0u; i < count; i++)
    {
        uint before = (column + across - 1u) % across;
        float height = heightAt(map, isRow ? uint2(i, column) : uint2(column, i), size);
        sum += abs(height - heightAt(map, isRow ? uint2(i, before) : uint2(before, i), size));
        range = float2(min(range.x, height), max(range.y, height));
    }
    return sum / float(count);
}

// The steps across the tile's edges, each with the largest one across the lines inside, then the lowest and highest point.
void measure(Sampler2D map, uint result)
{
    const uint lines = 32u;
    uint2 size;
    map.GetDimensions(size.x, size.y);
    float2 range = float2(1.0, 0.0);
    float4 steps = float4(stepAcross(map, size, 0u, false, range), 0.0, stepAcross(map, size, 0u, true, range), 0.0);
    for (uint i = 1u; i < lines; i++)
    {
        steps.y = max(steps.y, stepAcross(map, size, i * size.x / lines, false, range));
        steps.w = max(steps.w, stepAcross(map, size, i * size.y / lines, true, range));
    }
    Results[result] = steps;
    Results[result + 1u] = float4(range, 0.0, 0.0);
}

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain()
{
    measure(FirstSurface, 0u);
    measure(SecondSurface, 2u);
}
