// Where in a triangle a point of the screen is, such as a pixel's center, and how that changes to the pixels next to it, for compute shaders.
module vis_barycentrics;

public struct Barycentrics
{
    public float3 Weights; // perspective correct
    public float3 Dx;      // their change to the pixel on the right
    public float3 Dy;      // and to the one below
    public float Depth;    // reversed-Z, as SV_Position.z
    public float DepthWidth; // how much reversed-Z depth changes across the pixel, as fwidth(SV_Position.z)

    public vector<float, N> At<let N : int>(vector<float, N> a, vector<float, N> b, vector<float, N> c)
    {
        return a * Weights.x + b * Weights.y + c * Weights.z;
    }

    public vector<float, N> ChangeX<let N : int>(vector<float, N> a, vector<float, N> b, vector<float, N> c)
    {
        return a * Dx.x + b * Dx.y + c * Dx.z;
    }

    public vector<float, N> ChangeY<let N : int>(vector<float, N> a, vector<float, N> b, vector<float, N> c)
    {
        return a * Dy.x + b * Dy.y + c * Dy.z;
    }
};

// a, b and c are the corners in clip space and pixel is SV_Position.xy. Nothing is divided by the corners' w, so they may
// be behind the camera (Olano and Greer 1997, "Triangle scan conversion using 2D homogeneous coordinates").
public Barycentrics PixelBarycentrics(float4 a, float4 b, float4 c, float2 pixel, float2 size, float near)
{
    // Relative to the pixel, so that corners far outside the screen keep their precision.
    float2 ndc = float2(pixel.x / size.x * 2.0 - 1.0, 1.0 - pixel.y / size.y * 2.0);
    float3 w = float3(a.w, b.w, c.w);
    float3 x = float3(a.x, b.x, c.x) - ndc.x * w;
    float3 y = float3(a.y, b.y, c.y) - ndc.y * w;
    float3 edges = x.yzx * y.zxy - x.zxy * y.yzx;
    float sum = edges.x + edges.y + edges.z;

    Barycentrics o;
    if (abs(sum) < 1e-30)
    {
        // Edge on. Nothing rasterizes this, so it only keeps NaNs out.
        o.Weights = float3(1.0 / 3.0);
        o.Dx = o.Dy = float3(0.0);
        o.Depth = o.DepthWidth = 0.0;
        return o;
    }
    float over = 1.0 / sum;
    // Texel row 0 holds NDC y = +1.
    float3 edgesDx = (w.zxy * y.yzx - w.yzx * y.zxy) * (2.0 / size.x);
    float3 edgesDy = (x.zxy * w.yzx - x.yzx * w.zxy) * (-2.0 / size.y);
    o.Weights = edges * over;
    o.Dx = (edgesDx - o.Weights * (edgesDx.x + edgesDx.y + edgesDx.z)) * over;
    o.Dy = (edgesDy - o.Weights * (edgesDy.x + edgesDy.y + edgesDy.z)) * over;

    // Depth is near / view depth, which is what w holds.
    float viewDepth = dot(o.Weights, w);
    o.Depth = near / viewDepth;
    o.DepthWidth = near / (viewDepth * viewDepth) * (abs(dot(o.Dx, w)) + abs(dot(o.Dy, w)));
    return o;
}
