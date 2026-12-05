using System;
using Blish_HUD;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace BhModule.Community.Pathing.Entity {
    public partial class StandardTrail {

        private const float GLOW_BEAD_SPACING_PX   = 48f;
        private const float GLOW_BEAD_LENGTH_PX    = 10f;
        private const float GLOW_SPEED_PX_PER_STEP = 6f;
        private const float GLOW_CONTRAST          = 0.6f;

        private readonly struct GlowFrame {

            public float Phase   { get; }
            public float Spacing { get; }
            public float Length  { get; }
            public Color Color   { get; }

            public GlowFrame(float phase, float spacing, float length, Color color) {
                this.Phase   = phase;
                this.Spacing = spacing;
                this.Length  = length;
                this.Color   = color;
            }

        }

        private Vector3[][] _glowDistancesSource;
        private float[][]   _glowDistances;

        // Cumulative map plane distance at each point, rebuilt only if the points are replaced (e.g. by a script)
        private float[][] GetGlowDistances(Vector3[][] sectionPoints) {
            if (ReferenceEquals(_glowDistancesSource, sectionPoints)) return _glowDistances;

            var   distances = new float[sectionPoints.Length][];
            float total     = 0;

            for (int s = 0; s < sectionPoints.Length; s++) {
                var section          = sectionPoints[s];
                var sectionDistances = new float[section.Length];

                for (int i = 0; i < section.Length; i++) {
                    if (i > 0) {
                        float dx = section[i].X - section[i - 1].X;
                        float dy = section[i].Y - section[i - 1].Y;
                        total += (float)Math.Sqrt(dx * dx + dy * dy);
                    }

                    sectionDistances[i] = total;
                }

                distances[s] = sectionDistances;
            }

            _glowDistances       = distances;
            _glowDistancesSource = sectionPoints;

            return distances;
        }

        // Shared by all trails drawn within the same frame
        private static TimeSpan  _glowFrameTime;
        private static double    _glowFrameScale;
        private static bool      _glowFrameValid;
        private static GlowFrame _glowFrame;

        private static bool TryGetGlowFrame(in MapProjection projection, double scale, int speedSetting, Color trailColor, out GlowFrame glow) {
            var gameTime = GameService.Overlay.CurrentGameTime.TotalGameTime;

            if (gameTime != _glowFrameTime || scale != _glowFrameScale) {
                _glowFrameTime  = gameTime;
                _glowFrameScale = scale;
                _glowFrameValid = TryCalculateGlowFrame(in projection, gameTime, speedSetting, out _glowFrame);
            }

            glow = new GlowFrame(_glowFrame.Phase, _glowFrame.Spacing, _glowFrame.Length, GetGlowColor(trailColor));

            return _glowFrameValid;
        }

        private static bool TryCalculateGlowFrame(in MapProjection projection, TimeSpan gameTime, int speedSetting, out GlowFrame glow) {
            glow = default;

            var   origin     = projection.Project(0, 0);
            float pxPerWorld = (Vector2.Distance(origin, projection.Project(1, 0)) + Vector2.Distance(origin, projection.Project(0, 1))) / 2f;

            if (!(pxPerWorld > float.Epsilon) || float.IsInfinity(pxPerWorld)) return false;

            float spacing = (float)Math.Pow(2, Math.Round(Math.Log(GLOW_BEAD_SPACING_PX / pxPerWorld, 2)));

            double cycles = gameTime.TotalSeconds * speedSetting * GLOW_SPEED_PX_PER_STEP / GLOW_BEAD_SPACING_PX;
            float  phase  = (float)(cycles - Math.Floor(cycles)) * spacing;

            glow = new GlowFrame(phase, spacing, GLOW_BEAD_LENGTH_PX / pxPerWorld, Color.Transparent);

            return true;
        }

        // Light trails get darker beads and dark trails get lighter beads
        private static Color GetGlowColor(Color trailColor) {
            float luma = (0.2126f * trailColor.R + 0.7152f * trailColor.G + 0.0722f * trailColor.B) / 255f;

            return Color.Lerp(trailColor, luma > 0.5f ? Color.Black : Color.White, GLOW_CONTRAST);
        }

        private void DrawGlowBeads(SpriteBatch spriteBatch, in GlowFrame glow, Rectangle bounds, Vector2 thisPoint, Vector2 nextPoint, float startDistance, float endDistance, float angle, float opacity, float trailWidth) {
            float segmentLength = endDistance - startDistance;

            if (segmentLength <= 0) return;

            var color = glow.Color * opacity;

            // From the first bead that ends after this segment begins to the last bead that starts before it ends
            int first = (int)Math.Floor((startDistance - glow.Length - glow.Phase) / glow.Spacing) + 1;
            int last  = (int)Math.Ceiling((endDistance - glow.Phase) / glow.Spacing);

            for (int k = first; k < last; k++) {
                float bead = glow.Phase + k * glow.Spacing;

                // Clipped to the segment so beads wrap around corners
                float from = Math.Max(bead,               startDistance);
                float to   = Math.Min(bead + glow.Length, endDistance);

                if (to <= from) continue;

                var beadStart = Vector2.Lerp(thisPoint, nextPoint, (from - startDistance) / segmentLength);
                var beadEnd   = Vector2.Lerp(thisPoint, nextPoint, (to   - startDistance) / segmentLength);

                if (!bounds.Contains(beadStart) && !bounds.Contains(beadEnd)) continue;

                DrawLine(spriteBatch, beadStart, angle, Vector2.Distance(beadStart, beadEnd), color, trailWidth);
            }
        }

    }
}
