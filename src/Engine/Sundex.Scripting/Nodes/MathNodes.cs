using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;
using Dice = System.Random;

namespace Sundex.Scripting;

internal static class MathNodes
{
    // Arithmetic

    [SundexNode("math/add", Description = "a plus b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Add(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => x + y);

    [SundexNode("math/subtract", Description = "a minus b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Subtract(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => x - y);

    [SundexNode("math/multiply", Description = "a times b, each number of a vector by itself.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Multiply(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => x * y);

    [SundexNode("math/divide", Description = "a divided by b. Dividing by 0 gives 0.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Divide(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => y == 0f ? 0f : x / y);

    [SundexNode("math/remainder", Description = "What is left of a after taking away b as often as it fits, which is never negative for a positive b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Remainder(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => y == 0f ? 0f : x - y * MathF.Floor(x / y));

    [SundexNode("math/power", Description = "a to the power of b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Power(GraphValue a, GraphValue b) => Each(a, b, static (x, y) => float.IsFinite(MathF.Pow(x, y)) ? MathF.Pow(x, y) : 0f);

    [SundexNode("math/min", DisplayName = "Minimum", Description = "The smaller of a and b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Min(GraphValue a, GraphValue b) => Each(a, b, MathF.Min);

    [SundexNode("math/max", DisplayName = "Maximum", Description = "The larger of a and b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Max(GraphValue a, GraphValue b) => Each(a, b, MathF.Max);

    [SundexNode("math/negate", Description = "a with the other sign.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Negate(GraphValue a) => Each(a, a, static (x, _) => -x);

    [SundexNode("math/abs", DisplayName = "Absolute", Description = "a without its sign.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Abs(GraphValue a) => Each(a, a, static (x, _) => MathF.Abs(x));

    [SundexNode("math/sign", Description = "1 for a positive a, -1 for a negative one and 0 for 0.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Sign(GraphValue a) => Each(a, a, static (x, _) => x > 0f ? 1f : x < 0f ? -1f : 0f);

    [SundexNode("math/floor", DisplayName = "Round down", Description = "a rounded down.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Floor(GraphValue a) => Each(a, a, static (x, _) => MathF.Floor(x));

    [SundexNode("math/ceil", DisplayName = "Round up", Description = "a rounded up.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Ceil(GraphValue a) => Each(a, a, static (x, _) => MathF.Ceiling(x));

    [SundexNode("math/round", Description = "a rounded to the nearest whole number.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Round(GraphValue a) => Each(a, a, static (x, _) => MathF.Round(x, MidpointRounding.AwayFromZero));

    [SundexNode("math/fraction", Description = "The part of a after the point.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Fraction(GraphValue a) => Each(a, a, static (x, _) => x - MathF.Floor(x));

    [SundexNode("math/squareRoot", DisplayName = "Square root", Description = "The square root of a, or 0 for a negative one.", Pure = true)]
    public static float SquareRoot(float a) => MathF.Sqrt(MathF.Max(0f, a));

    // Comparison

    [SundexNode("math/equal", Description = "Whether a and b are the same.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"])]
    public static bool Equal(GraphValue a, GraphValue b) => a.Equals(b);

    [SundexNode("math/notEqual", DisplayName = "Not equal", Description = "Whether a and b differ.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"])]
    public static bool NotEqual(GraphValue a, GraphValue b) => !a.Equals(b);

    [SundexNode("math/less", Description = "Whether a is less than b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float"])]
    public static bool Less(GraphValue a, GraphValue b) => a.Float < b.Float;

    [SundexNode("math/lessOrEqual", DisplayName = "Less or equal", Description = "Whether a is at most b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float"])]
    public static bool LessOrEqual(GraphValue a, GraphValue b) => a.Float <= b.Float;

    [SundexNode("math/greater", Description = "Whether a is more than b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float"])]
    public static bool Greater(GraphValue a, GraphValue b) => a.Float > b.Float;

    [SundexNode("math/greaterOrEqual", DisplayName = "Greater or equal", Description = "Whether a is at least b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float"])]
    public static bool GreaterOrEqual(GraphValue a, GraphValue b) => a.Float >= b.Float;

    // Logic

    [SundexNode("math/and", Description = "Whether both are true.", Pure = true)]
    public static bool And(bool a, bool b) => a && b;

    [SundexNode("math/or", Description = "Whether at least one is true.", Pure = true)]
    public static bool Or(bool a, bool b) => a || b;

    [SundexNode("math/xor", DisplayName = "Either or", Description = "Whether exactly one is true.", Pure = true)]
    public static bool Xor(bool a, bool b) => a != b;

    [SundexNode("math/not", Description = "The opposite.", Pure = true)]
    public static bool Not(bool a) => !a;

    [SundexNode("math/select", Description = "a when the condition is true, else b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"])]
    public static GraphValue Select(bool condition, GraphValue a, GraphValue b) => condition ? a : b;

    // Between values

    [SundexNode("math/lerp", DisplayName = "Blend", Description = "A value between a and b.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float", "float2", "float3", "float4"])]
    public static GraphValue Lerp(GraphValue a, GraphValue b, [Socket("0 for a, 1 for b.")] float t = 0.5f) => GraphValue.FromParts(a.Type, Vector4.Lerp(a.Parts, b.Parts, t));

    [SundexNode("math/smoothStep", DisplayName = "Smooth step", Description = "0 below from, 1 above to, and a soft change between them.", Pure = true)]
    public static float SmoothStep(float from = 0f, float to = 1f, float value = 0.5f) => from == to ? value < from ? 0f : 1f : Smooth((value - from) / (to - from));

    [SundexNode("math/clamp", Description = "The value kept between min and max.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float", "float2", "float3", "float4"])]
    public static GraphValue Clamp(GraphValue value, GraphValue min, GraphValue max) => Each(Each(value, max, MathF.Min), min, MathF.Max);

    [SundexNode("math/random", Description = "A different number each time, between min and max.", Pure = true)]
    public static float Random(float min = 0f, float max = 1f) => min + (max - min) * Dice.Shared.NextSingle();

    [SundexNode("math/randomInt", DisplayName = "Random whole number", Description = "A different whole number each time, from min to max.", Pure = true)]
    public static int RandomInt(int min = 0, int max = 10) => min + (int)MathF.Min(Dice.Shared.NextSingle() * MathF.Max(0f, (float)max - min + 1f), MathF.Max(0f, (float)max - min));

    // Trigonometry, in degrees

    [SundexNode("math/sin", DisplayName = "Sine", Description = "The sine of an angle.", Pure = true)]
    public static float Sin(float degrees) => MathF.Sin(MathHelper.DegreesToRadians(degrees));

    [SundexNode("math/cos", DisplayName = "Cosine", Description = "The cosine of an angle.", Pure = true)]
    public static float Cos(float degrees) => MathF.Cos(MathHelper.DegreesToRadians(degrees));

    [SundexNode("math/tan", DisplayName = "Tangent", Description = "The tangent of an angle.", Pure = true)]
    public static float Tan(float degrees) => MathF.Tan(MathHelper.DegreesToRadians(degrees));

    [SundexNode("math/asin", DisplayName = "Arc sine", Description = "The angle that has this sine.", Pure = true)]
    [return: Socket("Degrees from -90 to 90.")]
    public static float Asin(float a) => MathHelper.RadiansToDegrees(MathF.Asin(Math.Clamp(a, -1f, 1f)));

    [SundexNode("math/acos", DisplayName = "Arc cosine", Description = "The angle that has this cosine.", Pure = true)]
    [return: Socket("Degrees from 0 to 180.")]
    public static float Acos(float a) => MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(a, -1f, 1f)));

    [SundexNode("math/atan2", DisplayName = "Arc tangent", Description = "The angle of the direction (x, y).", Pure = true)]
    [return: Socket("Degrees from -180 to 180.")]
    public static float Atan2(float y, float x = 1f) => MathHelper.RadiansToDegrees(MathF.Atan2(y, x));

    // Vectors

    [SundexNode("math/makeVector2", DisplayName = "Make 2 numbers", Description = "Puts 2 numbers together.", Pure = true)]
    public static Vector2 MakeVector2(float x, float y) => new Vector2(x, y);

    [SundexNode("math/makeVector3", DisplayName = "Make 3 numbers", Description = "Puts 3 numbers together, such as a position or a colour.", Pure = true)]
    public static Vector3 MakeVector3(float x, float y, float z) => new Vector3(x, y, z);

    [SundexNode("math/makeVector4", DisplayName = "Make 4 numbers", Description = "Puts 4 numbers together.", Pure = true)]
    public static Vector4 MakeVector4(float x, float y, float z, float w) => new Vector4(x, y, z, w);

    [SundexNode("math/split", Description = "The numbers of a vector.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float2", "float3", "float4"])]
    public static void Split(GraphValue value, out float x, out float y, out float z, out float w) =>
        (x, y, z, w) = (value.Parts.X, value.Parts.Y, value.Parts.Z, value.Parts.W);

    [SundexNode("math/length", Description = "How long a vector is.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float2", "float3", "float4"])]
    public static float Length(GraphValue a) => a.Parts.Length;

    [SundexNode("math/normalize", Description = "A vector made 1 long.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float2", "float3", "float4"])]
    public static GraphValue Normalize(GraphValue a) => a.Parts.LengthSquared < 1e-12f ? GraphValue.Zero(a.Type) : GraphValue.FromParts(a.Type, a.Parts.Normalized());

    [SundexNode("math/dot", DisplayName = "Dot product", Description = "The dot product of two vectors.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["float2", "float3", "float4"])]
    public static float Dot(GraphValue a, GraphValue b) => Vector4.Dot(a.Parts, b.Parts);

    [SundexNode("math/cross", DisplayName = "Cross product", Description = "The cross product of two vectors.", Pure = true)]
    public static Vector3 Cross(Vector3 a, Vector3 b) => Vector3.Cross(a, b);

    [SundexNode("math/rotate", DisplayName = "Rotate vector", Description = "Turns a vector.", Pure = true)]
    public static Vector3 Rotate(Vector3 a, [Socket("Degrees around x, then y, then z.")] Vector3 rotation) => Vector3.Transform(a, Pose.RotationOf(rotation));

    // Conversion

    [SundexNode("math/toInt", DisplayName = "To whole number", Description = "A whole number, rounded down.", Pure = true)]
    public static int ToInt(float a) => (int)MathF.Floor(a);

    [SundexNode("math/toFloat", DisplayName = "To number", Description = "A whole number as one with a point.", Pure = true)]
    public static float ToFloat(int a) => a;

    [SundexNode("math/toBool", DisplayName = "To true or false", Description = "Whether a number isn't 0.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["int", "float"])]
    public static bool ToBool(GraphValue a) => a.Parts != Vector4.Zero;

    [SundexNode("math/toText", DisplayName = "To text", Description = "A value as text.", Pure = true)]
    [NodeOption("type", "\"float\"", "The type of the values.", Choices = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"])]
    public static string ToText(GraphValue a) => a.ToString();

    [SundexNode("math/joinText", DisplayName = "Join text", Description = "a followed by b.", Pure = true)]
    public static string JoinText(string a = "", string b = "") => a + b;

    internal static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static GraphValue Each(GraphValue a, GraphValue b, Func<float, float, float> change)
    {
        // ponytail: whole numbers go through float, so they're exact up to 16 million. Give them code of their own if a game counts further.
        if (a.Type == GraphValueType.Int) return (int)Math.Clamp((double)change(a.Int, b.Int), int.MinValue, int.MaxValue);
        var (x, y) = (a.Parts, b.Parts);
        return GraphValue.FromParts(a.Type, new Vector4(change(x.X, y.X), change(x.Y, y.Y), change(x.Z, y.Z), change(x.W, y.W)));
    }
}
