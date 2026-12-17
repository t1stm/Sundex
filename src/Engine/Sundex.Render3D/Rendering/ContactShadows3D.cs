// Copyright 2023 Sony Interactive Entertainment.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// A copy of the License is in Assets/Shaders/LICENSE-bend-sss.txt.
//
// Changed for Sundex: BuildDispatchList from Bend Studio's bend_sss_cpu.h, ported to C#. The render bounds are
// the whole viewport, and the depth range is never expanded (Vulkan's is [0, 1]).

using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>The compute dispatches that draw a light's screen-space contact shadows (contact_shadows.slang).</summary>
internal static class ContactShadows3D
{
    public const int WaveSize = 64;
    public const int MaxDispatches = 8;

    public struct Dispatch
    {
        public int WaveCountX, WaveCountY, WaveCountZ; // compute groups
        public Vector2i WaveOffset;                     // the shader's WaveOffset
    }

    /// <summary>
    ///     Fills <paramref name="dispatches" /> for a light at <paramref name="lightProjection" />: the light against the
    ///     view-projection, before the divide by w. A directional light is (direction towards the light, 0). Returns the
    ///     dispatch count, and the shader's LightCoordinate in <paramref name="lightCoordinate" />.
    /// </summary>
    public static int BuildDispatchList(Vector4 lightProjection, int width, int height, Span<Dispatch> dispatches,
        out Vector4 lightCoordinate)
    {
        var count = 0;

        // Floating point division in the shader has a practical limit for precision when the light is *very* far off
        // screen (~1m pixels+), so the light's XY uses an adjusted w for these extreme values.
        var xyLightW = lightProjection.W;
        const float fpLimit = 0.000002f * WaveSize;
        if (xyLightW >= 0 && xyLightW < fpLimit) xyLightW = fpLimit;
        else if (xyLightW < 0 && xyLightW > -fpLimit) xyLightW = -fpLimit;

        lightCoordinate = new Vector4(
            (lightProjection.X / xyLightW * +0.5f + 0.5f) * width,
            (lightProjection.Y / xyLightW * -0.5f + 0.5f) * height,
            lightProjection.W == 0 ? 0 : lightProjection.Z / lightProjection.W,
            lightProjection.W > 0 ? 1 : -1);

        var lightX = (int)(lightCoordinate.X + 0.5f);
        var lightY = (int)(lightCoordinate.Y + 0.5f);

        // Make the bounds inclusive, relative to the light.
        Span<int> biased = [0 - lightX, -(height - lightY), width - lightX, -(0 - lightY)];
        Span<int> bounds = stackalloc int[4];

        // Process 4 quadrants around the light center. They each form a rectangle with one corner on the light XY
        // coordinate. If the rectangle isn't square, it will need breaking in two on the larger axis.
        // 0 = bottom left, 1 = bottom right, 2 = top left, 3 = top right.
        for (var q = 0; q < 4; q++)
        {
            // Quads 0 and 3 need to be +1 vertically, 1 and 2 need to be +1 horizontally.
            var vertical = q == 0 || q == 3;
            bounds[0] = Math.Max(0, (q & 1) != 0 ? biased[0] : -biased[2]) / WaveSize;
            bounds[1] = Math.Max(0, (q & 2) != 0 ? biased[1] : -biased[3]) / WaveSize;
            bounds[2] = Math.Max(0, ((q & 1) != 0 ? biased[2] : -biased[0]) + WaveSize * (vertical ? 1 : 2) - 1) / WaveSize;
            bounds[3] = Math.Max(0, ((q & 2) != 0 ? biased[3] : -biased[1]) + WaveSize * (vertical ? 2 : 1) - 1) / WaveSize;

            if (bounds[2] - bounds[0] <= 0 || bounds[3] - bounds[1] <= 0) continue;

            var biasX = q == 2 || q == 3 ? 1 : 0;
            var biasY = q == 1 || q == 3 ? 1 : 0;

            var first = count++;
            ref var disp = ref dispatches[first];
            disp.WaveCountX = WaveSize;
            disp.WaveCountY = bounds[2] - bounds[0];
            disp.WaveCountZ = bounds[3] - bounds[1];
            disp.WaveOffset = new Vector2i(((q & 1) != 0 ? bounds[0] : -bounds[2]) + biasX,
                ((q & 2) != 0 ? -bounds[3] : bounds[1]) + biasY);

            // We want the far corner of this quadrant relative to the light, as we need to know where the diagonal
            // light ray intersects with the edge of the bounds.
            var axisDelta = q switch
            {
                1 => +biased[2] + biased[1],
                2 => -biased[0] - biased[3],
                3 => -biased[2] + biased[3],
                _ => +biased[0] - biased[1]
            };
            axisDelta = (axisDelta + WaveSize - 1) / WaveSize;
            if (axisDelta <= 0) continue;

            var second = count++;
            ref var disp2 = ref dispatches[second];
            // Take a copy of the current volume.
            disp2 = disp;
            switch (q)
            {
                case 0:
                    // Split on Y, split becomes -1 larger on x.
                    disp2.WaveCountZ = Math.Min(disp.WaveCountZ, axisDelta);
                    disp.WaveCountZ -= disp2.WaveCountZ;
                    disp2.WaveOffset.Y = disp.WaveOffset.Y + disp.WaveCountZ;
                    disp2.WaveOffset.X--;
                    disp2.WaveCountY++;
                    break;
                case 1:
                    // Split on X, split becomes +1 larger on y.
                    disp2.WaveCountY = Math.Min(disp.WaveCountY, axisDelta);
                    disp.WaveCountY -= disp2.WaveCountY;
                    disp2.WaveOffset.X = disp.WaveOffset.X + disp.WaveCountY;
                    disp2.WaveCountZ++;
                    break;
                case 2:
                    // Split on X, split becomes -1 larger on y.
                    disp2.WaveCountY = Math.Min(disp.WaveCountY, axisDelta);
                    disp.WaveCountY -= disp2.WaveCountY;
                    disp.WaveOffset.X += disp2.WaveCountY;
                    disp2.WaveCountZ++;
                    disp2.WaveOffset.Y--;
                    break;
                default:
                    // Split on Y, split becomes +1 larger on x.
                    disp2.WaveCountZ = Math.Min(disp.WaveCountZ, axisDelta);
                    disp.WaveCountZ -= disp2.WaveCountZ;
                    disp.WaveOffset.Y += disp2.WaveCountZ;
                    disp2.WaveCountY++;
                    break;
            }

            // Remove if too small.
            if (disp2.WaveCountY <= 0 || disp2.WaveCountZ <= 0)
                disp2 = dispatches[--count];
            if (disp.WaveCountY <= 0 || disp.WaveCountZ <= 0)
                disp = dispatches[--count];
        }

        // Scale the shader values by the wave count, the shader expects this.
        for (var i = 0; i < count; i++) dispatches[i].WaveOffset *= WaveSize;
        return count;
    }
}
