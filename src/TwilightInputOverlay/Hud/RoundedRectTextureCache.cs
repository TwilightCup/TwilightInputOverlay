using System.Collections.Generic;
using UnityEngine;

namespace TwilightInputOverlay
{
    /// <summary>
    /// Generates and caches textures used to draw key cells. Fill and border are
    /// drawn as white "mask" textures that are tinted via GUI.color at draw time,
    /// so animated/fading colors never force texture regeneration — only the
    /// shape geometry (size/radius/border width) is baked. The border is drawn
    /// after the fill so it is always on top. There is also a split-fill variant
    /// used by the combined left/right hand key, which lets each half keep its
    /// own fill color while sharing one outer shape (two colors cannot be tinted
    /// in a single draw, so that one remains color-baked).
    /// </summary>
    internal static class RoundedRectTextureCache
    {
        private struct FillMaskKey
        {
            public int Width;
            public int Height;
            public int Radius;
        }

        private struct SplitFillKey
        {
            public int Width;
            public int Height;
            public int Radius;
            public uint FirstFill;
            public uint SecondFill;
            public bool Vertical;
        }

        private struct BorderMaskKey
        {
            public int Width;
            public int Height;
            public int Radius;
            public int BorderWidth;
        }

        // One rounded "end" of a bar: either width x radius (top/bottom cap for
        // vertical bars) or radius x height (left/right cap for horizontal bars
        // in Vertical Layout). Used by RainingKeysOverlay so a growing bar never
        // re-bakes a full-size texture every frame.
        private struct EndCapKey
        {
            public int Span;
            public int Radius;
            public bool Horizontal; // false = top/bottom cap; true = left/right cap
            public bool StartEdge;  // top (when vertical) or left (when horizontal)
        }

        private static readonly Dictionary<FillMaskKey, Texture2D> FillMaskCache = new Dictionary<FillMaskKey, Texture2D>();
        private static readonly Dictionary<SplitFillKey, Texture2D> SplitFillCache = new Dictionary<SplitFillKey, Texture2D>();
        private static readonly Dictionary<BorderMaskKey, Texture2D> BorderMaskCache = new Dictionary<BorderMaskKey, Texture2D>();
        private static readonly Dictionary<EndCapKey, Texture2D> EndCapCache = new Dictionary<EndCapKey, Texture2D>();

        // Diagnostics counters for the Raining Keys debug logging: how often the
        // fill-mask cache is asked for a texture vs. how often it actually bakes
        // a new one (a bake is a Texture2D + Color32[] allocation). A high
        // bake-per-second rate while the HUD is static means something is
        // re-baking every frame, which is the first thing to check on a memory
        // growth report. EndCapCalls/EndCapBakes track the Raining bar end caps
        // the same way; both should stay ~0 in steady state.
        public static int FillCalls;
        public static int FillBakes;
        public static int EndCapCalls;
        public static int EndCapBakes;
        public static int FillCacheCount => FillMaskCache.Count;
        public static int EndCapCacheCount => EndCapCache.Count;

        /// <summary>White fill mask; tint with GUI.color to apply the actual fill color.</summary>
        public static Texture2D GetFillMask(int width, int height, int radius)
        {
            FillCalls++;
            width = Mathf.Max(1, width);
            height = Mathf.Max(1, height);
            radius = ClampRadius(width, height, radius);

            var key = new FillMaskKey { Width = width, Height = height, Radius = radius };
            Texture2D tex;
            if (FillMaskCache.TryGetValue(key, out tex))
                return tex;

            if (FillMaskCache.Count > 32)
                FillMaskCache.Clear();
            tex = BuildFillMask(width, height, radius);
            FillBakes++;
            FillMaskCache[key] = tex;
            return tex;
        }

        /// <summary>
        /// Dual-key split fill. When <paramref name="vertical"/> is false,
        /// <paramref name="firstFill"/> occupies the left half and
        /// <paramref name="secondFill"/> the right half. When true (90° CCW
        /// vertical layout), <paramref name="firstFill"/> occupies the bottom
        /// half and <paramref name="secondFill"/> the top half.
        /// </summary>
        public static Texture2D GetSplitFill(int width, int height, int radius,
            Color firstFill, Color secondFill, bool vertical = false)
        {
            width = Mathf.Max(1, width);
            height = Mathf.Max(1, height);
            radius = ClampRadius(width, height, radius);

            var key = new SplitFillKey
            {
                Width = width,
                Height = height,
                Radius = radius,
                FirstFill = Pack(firstFill),
                SecondFill = Pack(secondFill),
                Vertical = vertical,
            };
            Texture2D tex;
            if (SplitFillCache.TryGetValue(key, out tex))
                return tex;

            if (SplitFillCache.Count > 64)
                SplitFillCache.Clear();
            tex = BuildSplitFill(width, height, radius, firstFill, secondFill, vertical);
            SplitFillCache[key] = tex;
            return tex;
        }

        /// <summary>White border mask; tint with GUI.color to apply the actual border color.</summary>
        public static Texture2D GetBorderMask(int width, int height, int radius, int borderWidth)
        {
            width = Mathf.Max(1, width);
            height = Mathf.Max(1, height);
            radius = ClampRadius(width, height, radius);
            borderWidth = Mathf.Max(0, borderWidth);

            var key = new BorderMaskKey
            {
                Width = width,
                Height = height,
                Radius = radius,
                BorderWidth = borderWidth,
            };
            Texture2D tex;
            if (BorderMaskCache.TryGetValue(key, out tex))
                return tex;

            if (BorderMaskCache.Count > 32)
                BorderMaskCache.Clear();
            tex = BuildBorderMask(width, height, radius, borderWidth);
            BorderMaskCache[key] = tex;
            return tex;
        }

        /// <summary>White rounded end cap for a vertical bar:
        /// <paramref name="width"/> x <paramref name="radius"/> pixels with the
        /// corners of the top or bottom edge rounded and the opposite edge
        /// straight. The top and bottom caps of a bar are built from the same
        /// reference shape so they tile with a plain middle band into an exact
        /// rounded rectangle — see RainingKeysOverlay.DrawVerticalBars. The cap
        /// is baked once per width/radius, so a bar whose height changes every
        /// frame never re-bakes.</summary>
        public static Texture2D GetEndCap(int width, int radius, bool top)
        {
            EndCapCalls++;
            width = Mathf.Max(1, width);
            radius = Mathf.Max(0, Mathf.Min(radius, width / 2));

            var key = new EndCapKey { Span = width, Radius = radius, Horizontal = false, StartEdge = top };
            Texture2D tex;
            if (EndCapCache.TryGetValue(key, out tex))
                return tex;

            if (EndCapCache.Count > 64)
                EndCapCache.Clear();
            tex = BuildEndCap(width, radius, top);
            EndCapBakes++;
            EndCapCache[key] = tex;
            return tex;
        }

        /// <summary>White rounded end cap for a horizontal bar (Vertical Layout):
        /// <paramref name="radius"/> x <paramref name="height"/> pixels with the
        /// corners of the left or right edge rounded and the opposite edge
        /// straight. Tiles with a plain middle band into an exact rounded
        /// rectangle without re-baking as the bar's length changes.</summary>
        public static Texture2D GetHorizontalEndCap(int height, int radius, bool left)
        {
            EndCapCalls++;
            height = Mathf.Max(1, height);
            radius = Mathf.Max(0, Mathf.Min(radius, height / 2));

            var key = new EndCapKey { Span = height, Radius = radius, Horizontal = true, StartEdge = left };
            Texture2D tex;
            if (EndCapCache.TryGetValue(key, out tex))
                return tex;

            if (EndCapCache.Count > 64)
                EndCapCache.Clear();
            tex = BuildHorizontalEndCap(height, radius, left);
            EndCapBakes++;
            EndCapCache[key] = tex;
            return tex;
        }

        private static int ClampRadius(int width, int height, int radius)
        {
            return Mathf.Max(0, Mathf.Min(radius, Mathf.Min(width, height) / 2));
        }

        private static Texture2D BuildFillMask(int width, int height, int radius)
        {
            var tex = new Texture2D(width, height, TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float coverage;
                    bool inside = ShapeCoverage(x + 0.5f, y + 0.5f, width, height, radius, out coverage);
                    Color c = new Color(1f, 1f, 1f, inside ? coverage : 0f);
                    pixels[y * width + x] = c;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D BuildSplitFill(int width, int height, int radius,
            Color firstFill, Color secondFill, bool vertical)
        {
            var tex = new Texture2D(width, height, TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            float mid = (vertical ? height : width) * 0.5f;
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                float py = y + 0.5f;
                for (int x = 0; x < width; x++)
                {
                    float px = x + 0.5f;
                    float coverage;
                    bool inside = ShapeCoverage(px, py, width, height, radius, out coverage);
                    Color c = new Color(0f, 0f, 0f, 0f);
                    if (inside)
                    {
                        // In IMGUI, texture row y=0 renders at the bottom of the
                        // drawn rect, so py < mid maps to the bottom half (Key1
                        // under 90° CCW rotation) and py >= mid to the top half.
                        bool isFirst = vertical ? (py < mid) : (px < mid);
                        c = isFirst ? firstFill : secondFill;
                        c.a *= coverage;
                    }
                    pixels[y * width + x] = c;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D BuildBorderMask(int width, int height, int radius, int borderWidth)
        {
            var tex = new Texture2D(width, height, TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    float alpha = 0f;

                    float coverage;
                    bool inside = ShapeCoverage(px, py, width, height, radius, out coverage);
                    if (inside && borderWidth > 0)
                    {
                        float edgeDist = EdgeDistance(px, py, width, height, radius);
                        if (edgeDist <= borderWidth)
                        {
                            alpha = radius <= 0f
                                ? 1f
                                : Mathf.Clamp01(borderWidth - edgeDist + 0.5f);
                        }
                    }
                    pixels[y * width + x] = new Color(1f, 1f, 1f, alpha);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        /// <summary>The top or bottom half of a 2*radius-high rounded rect:
        /// pixels are sampled from ShapeCoverage's reference shape so the arc
        /// geometry matches BuildFillMask exactly, and the inner edge (the
        /// straight one) lands at full coverage so the cap tiles seamlessly with
        /// the plain middle band.
        /// The sample rows are MIRRORED on purpose: in IMGUI a texture's first
        /// pixels row renders at the BOTTOM of the drawn rect (all previous
        /// masks in this plugin are vertically symmetric, so they never exposed
        /// this), so the rounded edge is placed on the row that ends up at the
        /// cap's outer end — the top cap's rounded edge at the rect's top, the
        /// bottom cap's at the rect's bottom.</summary>
        private static Texture2D BuildEndCap(int width, int radius, bool top)
        {
            var tex = new Texture2D(width, Mathf.Max(1, radius), TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            int refHeight = 2 * radius; // reference rounded-rect height
            var pixels = new Color32[width * Mathf.Max(1, radius)];
            for (int y = 0; y < radius; y++)
            {
                // Reference rows run top-down: [0, radius) rounded top, then
                // [radius, 2*radius) rounded bottom. Map them mirrored so the
                // rounded edge lands on the row IMGUI renders at the outer end.
                int fy = top ? (radius - 1 - y) : (2 * radius - 1 - y);
                for (int x = 0; x < width; x++)
                {
                    float coverage;
                    bool inside = ShapeCoverage(x + 0.5f, fy + 0.5f, width, refHeight, radius, out coverage);
                    pixels[y * width + x] = new Color(1f, 1f, 1f, inside ? coverage : 0f);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        /// <summary>The left or right half of a 2*radius-wide rounded rect:
        /// x=0 renders at the left of the drawn rect in IMGUI and the shape is
        /// vertically symmetric, so left samples [0, radius) and right samples
        /// [radius, 2*radius) directly.</summary>
        private static Texture2D BuildHorizontalEndCap(int height, int radius, bool left)
        {
            int capW = Mathf.Max(1, radius);
            var tex = new Texture2D(capW, height, TextureFormat.ARGB32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            int refWidth = 2 * radius;
            var pixels = new Color32[capW * height];
            for (int y = 0; y < height; y++)
            {
                float py = y + 0.5f;
                for (int x = 0; x < radius; x++)
                {
                    int fx = left ? x : (radius + x);
                    float coverage;
                    bool inside = ShapeCoverage(fx + 0.5f, py, refWidth, height, radius, out coverage);
                    pixels[y * capW + x] = new Color(1f, 1f, 1f, inside ? coverage : 0f);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static bool ShapeCoverage(float px, float py, int width, int height, int radius, out float coverage)
        {
            if (radius <= 0)
            {
                // Pixel centers are always inside the rectangle.
                coverage = 1f;
                return true;
            }

            float r = radius;
            float nx = Mathf.Clamp(px, r, width - r);
            float ny = Mathf.Clamp(py, r, height - r);
            float dist = Vector2.Distance(new Vector2(px, py), new Vector2(nx, ny));
            if (dist > r)
            {
                coverage = 0f;
                return false;
            }

            coverage = Mathf.Clamp01((r - dist) + 0.5f);
            return true;
        }

        private static float EdgeDistance(float px, float py, int width, int height, int radius)
        {
            if (radius <= 0)
            {
                return Mathf.Min(Mathf.Min(px, width - px), Mathf.Min(py, height - py));
            }

            float r = radius;
            float nx = Mathf.Clamp(px, r, width - r);
            float ny = Mathf.Clamp(py, r, height - r);
            float dist = Vector2.Distance(new Vector2(px, py), new Vector2(nx, ny));
            return r - dist;
        }

        private static uint Pack(Color c)
        {
            uint r = (uint)(Mathf.Clamp01(c.r) * 255f + 0.5f);
            uint g = (uint)(Mathf.Clamp01(c.g) * 255f + 0.5f);
            uint b = (uint)(Mathf.Clamp01(c.b) * 255f + 0.5f);
            uint a = (uint)(Mathf.Clamp01(c.a) * 255f + 0.5f);
            return (r << 24) | (g << 16) | (b << 8) | a;
        }
    }
}
