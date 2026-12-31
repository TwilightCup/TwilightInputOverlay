using System.Collections.Generic;
using UnityEngine;

namespace TwilightInputOverlay
{
    /// <summary>
    /// "Raining Keys": by default, when a key of the first HUD row
    /// (<see cref="SettingsModel.Rows"/>[0], the visually top row) is pressed, a bar
    /// (rectangle) appears above that key and scrolls upward. When
    /// <see cref="SettingsModel.RainingReverse"/> is enabled, the effect applies to the
    /// last HUD row (<c>Rows[Rows.Count - 1]</c>, the visually bottom row) instead and
    /// bars appear below that key and scroll downward.
    /// <para>
    /// When <see cref="SettingsModel.VerticalLayout"/> is enabled (grid rotated 90°
    /// CCW), Raining Keys rotates with it: normal mode originates from the leftmost
    /// column (<c>Rows[0]</c>) and scrolls leftward; reverse mode originates from the
    /// rightmost column (<c>Rows[Rows.Count - 1]</c>) and scrolls rightward. Dual keys
    /// split bottom/top so each half gets its own horizontal lane.
    /// </para>
    /// <para>
    /// While the key is held, the bar's leading edge extends at the flow speed; after
    /// release the whole bar keeps translating in the same direction until it leaves
    /// the region, then it disappears. Pressing again during the release animation
    /// spawns another bar that animates independently, so several bars can be visible
    /// at once.
    /// </para>
    /// <para>
    /// Bars are clipped to a rectangular region whose cross-axis span is the active
    /// row's total span, whose flow-axis extent is
    /// <see cref="SettingsModel.RainingHeight"/> and whose anchor edge sits
    /// <see cref="SettingsModel.RainingGap"/> away from the row; the region itself is
    /// not drawn. A held bar's anchor edge is pinned at the region's anchor edge (so
    /// the gap never clips that rounded end cap away — with gap 0 it coincides with the
    /// key edge); the clip only ever straight-cuts a bar that extends past the region's
    /// far edge.
    /// A width-1 dual key spawns one bar per half (each listening to its own keybind),
    /// like the per-half pressed style of the HUD keys; a configured fixed width is split in
    /// two, so each half bar is half the width and the two halves stay adjacent with their
    /// seam at the key's centre. A single bar's width defaults to the width of the key it
    /// originates from; a fixed width can be configured instead.
    /// Bars are plain rectangles by default, or rounded rectangles when
    /// <see cref="SettingsModel.RainingRadius"/> &gt; 0. All Raining Keys values are
    /// HUD-space and scale with <see cref="SettingsModel.Scale"/>.
    /// </para>
    /// <para>
    /// The row geometry (cell size, spacing, row origin, key width) is computed with the
    /// same formulas as <see cref="InputHud"/>; keep the two in sync if the layout math
    /// ever changes.
    /// </para>
    /// </summary>
    public class RainingKeysOverlay : MonoBehaviour
    {
        /// <summary>
        /// One active bar along the flow axis (screen Y in horizontal layout, screen X
        /// in vertical layout). Screen Y grows downward and screen X grows rightward,
        /// so in both orientations normal mode scrolls in the negative direction (up or
        /// left) and reverse mode scrolls in the positive direction (down or right).
        /// While <see cref="Held"/> the anchor edge stays pinned at the region's anchor
        /// edge (<see cref="SettingsModel.RainingGap"/> from the active row) and only
        /// the leading edge extends; once released the whole bar translates.
        /// </summary>
        private sealed class Bar
        {
            public float Start; // screen TopY (horizontal layout) or LeftX (vertical layout)
            public float End;   // screen BottomY (horizontal layout) or RightX (vertical layout)
            public bool Held;   // true while the key is held (leading edge extends)
        }

        /// <summary>
        /// Per-input-slot state. The slot scheme mirrors <see cref="InputHud"/>'s fade
        /// slots: a single key uses id*2, a dual key uses id*2 (left half) and id*2+1
        /// (right half), so layout edits drop stale entries naturally.
        /// </summary>
        private sealed class Rain
        {
            public bool WasPressed;
            public readonly List<Bar> Bars = new List<Bar>();
        }

        /// <summary>Defensive cap on concurrent bars per slot (a release animation is
        /// finite, so this only guards pathological states).</summary>
        private const int MaxBarsPerSlot = 32;

        private Dictionary<int, Rain> _rains = new Dictionary<int, Rain>();
        private bool _wasReverse;
        private bool _wasVertical;

        // ── Debug logging (SettingsModel.DebugInfo) ───────────────────────
        // When on, per-second stats are logged to the BepInEx log: concurrent
        // bar count and tallest bar (px), the rounded-rect caches' call / bake
        // rates (a bake allocates a Texture2D + Color32[]; bakes are the
        // full-size fill masks, capBakes the bar end caps), the cache sizes,
        // and the managed-memory trend. In steady state bakes and capBakes
        // should both be ~0 — a sustained nonzero rate means something is
        // re-baking every frame, the first thing to check on a memory report.
        private float _debugTimer;
        private int _debugMaxBars;
        private float _debugMaxBarHeight;
        private int _debugBakeStart;
        private int _debugCapBakeStart;
        private long _debugLastMem;
        private bool _wasDebug;

        private static int SlotOf(KeyEntry e, int half)
        {
            // half -1/0 = single or left half, 1 = right half of a dual key.
            return half <= 0 ? e.Id * 2 : e.Id * 2 + 1;
        }

        private void Update()
        {
            var cfg = ConfigService.Instance;
            if (cfg == null) return;
            var s = cfg.Settings;

            if (!s.DebugInfo)
            {
                _debugTimer = 0f;
                _debugMaxBars = 0;
                _debugMaxBarHeight = 0f;
                _debugBakeStart = RoundedRectTextureCache.FillBakes;
                _debugCapBakeStart = RoundedRectTextureCache.EndCapBakes;
                _wasDebug = false;
            }
            else if (!_wasDebug)
            {
                _wasDebug = true;
                _debugLastMem = System.GC.GetTotalMemory(false);
                Plugin.Logger.LogInfo(string.Format(
                    "[RainingKeys] debug logging enabled: enabled={0} reverse={1} vertical={2} height={3} gap={4} speed={5} width={6} radius={7} scale={8}",
                    s.RainingEnabled, s.RainingReverse, s.VerticalLayout, s.RainingHeight, s.RainingGap, s.RainingSpeed, s.RainingWidth, s.RainingRadius, s.Scale));
            }

            bool reverse = s.RainingReverse;
            bool vertical = s.VerticalLayout;
            float speed = Mathf.Max(0f, s.RainingSpeed * s.Scale);
            if (!s.RainingEnabled || !s.ShowHud || s.Rows == null || s.Rows.Count == 0 || speed <= 0f)
            {
                _rains.Clear();
                _wasReverse = reverse;
                _wasVertical = vertical;
                return;
            }

            // Drop in-flight bars when the scroll direction or layout orientation
            // flips so old bars do not drift across the keys into the new region.
            if (reverse != _wasReverse || vertical != _wasVertical)
            {
                _rains.Clear();
                _wasReverse = reverse;
                _wasVertical = vertical;
            }

            // Same layout math as InputHud.OnGUI: keep in sync.
            float cell = Mathf.Max(8f, 56f * s.Scale);
            float spacing = Mathf.Max(0f, s.Spacing * s.Scale);
            float blockSpan = s.Rows.Count * cell + (s.Rows.Count - 1) * spacing;
            float regionExtentPx = Mathf.Max(1f, s.RainingHeight * s.Scale);
            float gapPx = Mathf.Max(0f, s.RainingGap * s.Scale);

            float regionMin;
            float regionMax;
            if (vertical)
            {
                float blockLeft = s.OffsetX;
                float blockRight = blockLeft + blockSpan;
                if (reverse)
                {
                    regionMin = blockRight + gapPx;
                    regionMax = regionMin + regionExtentPx;
                }
                else
                {
                    regionMax = blockLeft - gapPx;
                    regionMin = regionMax - regionExtentPx;
                }
            }
            else
            {
                float blockTop = Screen.height - s.OffsetY - blockSpan;
                float blockBottom = Screen.height - s.OffsetY;
                if (reverse)
                {
                    regionMin = blockBottom + gapPx;
                    regionMax = regionMin + regionExtentPx;
                }
                else
                {
                    regionMax = blockTop - gapPx;
                    regionMin = regionMax - regionExtentPx;
                }
            }
            float dt = Time.deltaTime;
            if (dt <= 0f) dt = Time.unscaledDeltaTime;
            if (dt <= 0f) dt = 1f / 60f;

            var row = reverse ? s.Rows[s.Rows.Count - 1] : s.Rows[0];
            var next = new Dictionary<int, Rain>();
            for (int i = 0; i < row.Keys.Count; i++)
            {
                var e = row.Keys[i];
                if (e.Blank) continue;

                if (e.Width == 1 && e.Dual)
                {
                    Advance(next, SlotOf(e, 0), InputState.IsHeld(e.Key1), regionMax, regionMin, speed, dt, reverse);
                    Advance(next, SlotOf(e, 1), InputState.IsHeld(e.Key2), regionMax, regionMin, speed, dt, reverse);
                }
                else
                {
                    Advance(next, SlotOf(e, -1), InputState.IsHeld(e.Key1), regionMax, regionMin, speed, dt, reverse);
                }
            }
            _rains = next;

            if (s.DebugInfo)
                LogDebugStats(s, regionExtentPx, gapPx, dt);
        }

        private void LogDebugStats(SettingsModel s, float regionExtentPx, float gapPx, float dt)
        {
            int bars = 0;
            float maxLen = 0f;
            foreach (var kv in _rains)
            {
                bars += kv.Value.Bars.Count;
                var list = kv.Value.Bars;
                for (int i = 0; i < list.Count; i++)
                {
                    float len = list[i].End - list[i].Start;
                    if (len > maxLen) maxLen = len;
                }
            }
            _debugMaxBars = Mathf.Max(_debugMaxBars, bars);
            _debugMaxBarHeight = Mathf.Max(_debugMaxBarHeight, maxLen);

            _debugTimer += dt;
            if (_debugTimer < 1f)
                return;

            // A held bar's length is bounded by the region extent (anchor pinned at
            // the region's anchor edge, leading edge clamped to the far edge); warn
            // if a bar ever exceeds that, which would mean the clamp stopped working.
            float bound = regionExtentPx + gapPx + 1f;
            if (_debugMaxBarHeight > bound)
                Plugin.Logger.LogWarning(string.Format(
                    "[RainingKeys] bar length exceeded bound: max={0:0.##}px bound={1:0.##}px (height={2} gap={3} scale={4})",
                    _debugMaxBarHeight, bound, s.RainingHeight, s.RainingGap, s.Scale));

            int bakes = RoundedRectTextureCache.FillBakes - _debugBakeStart;
            int capBakes = RoundedRectTextureCache.EndCapBakes - _debugCapBakeStart;
            long mem = System.GC.GetTotalMemory(false);
            long delta = mem - _debugLastMem;
            Plugin.Logger.LogInfo(string.Format(
                "[RainingKeys] 1s: bars(max)={0} barLen(max)={1:0.##}px regionLen={2:0.##}px fillTexCalls={3} bakes={4}/s capBakes={5}/s cache={6} gcMem={7:0.0}MB delta={8:+#0.0;-#0.0}MB/s",
                _debugMaxBars, _debugMaxBarHeight, regionExtentPx,
                RoundedRectTextureCache.FillCalls, bakes, capBakes,
                RoundedRectTextureCache.FillCacheCount + RoundedRectTextureCache.EndCapCacheCount,
                mem / (1024f * 1024f), delta / (1024f * 1024f)));

            _debugTimer = 0f;
            _debugMaxBars = 0;
            _debugMaxBarHeight = 0f;
            _debugBakeStart = RoundedRectTextureCache.FillBakes;
            _debugCapBakeStart = RoundedRectTextureCache.EndCapBakes;
            _debugLastMem = mem;
        }

        private void Advance(Dictionary<int, Rain> next, int slot, bool pressed,
            float regionMax, float regionMin, float speed, float dt, bool reverse)
        {
            Rain rain;
            if (!_rains.TryGetValue(slot, out rain))
                rain = new Rain();

            // Rising edge: a new bar appears with length 0 at the region's anchor edge
            // (regionMax in normal mode: above top row or left of leftmost column;
            // regionMin in reverse mode: below bottom row or right of rightmost column).
            // That anchor edge stays pinned while held so its rounded end cap is never
            // clipped away by the region.
            if (pressed && !rain.WasPressed)
            {
                if (rain.Bars.Count >= MaxBarsPerSlot)
                    rain.Bars.RemoveAt(0);
                float anchor = reverse ? regionMin : regionMax;
                rain.Bars.Add(new Bar { Start = anchor, End = anchor, Held = true });
            }
            rain.WasPressed = pressed;

            var kept = new List<Bar>(rain.Bars.Count);
            foreach (var bar in rain.Bars)
            {
                if (bar.Held && pressed)
                {
                    // While held the leading edge extends across the region, but
                    // never past its far edge: the region clip hides anything
                    // beyond it anyway, and stopping there keeps the bar's length
                    // bounded (a held bar is never removed, so an unclamped edge
                    // would grow without limit).
                    if (reverse)
                        bar.End = Mathf.Min(regionMax, bar.End + speed * dt);
                    else
                        bar.Start = Mathf.Max(regionMin, bar.Start - speed * dt);
                }
                if (bar.Held && !pressed)
                    bar.Held = false;                    // just released: start translating
                if (!bar.Held)
                {
                    // Released: the whole bar keeps moving at the same speed.
                    float delta = reverse ? speed * dt : -speed * dt;
                    bar.Start += delta;
                    bar.End += delta;
                }
                if (reverse ? bar.Start >= regionMax : bar.End <= regionMin)
                    continue;                            // fully outside the region: gone
                kept.Add(bar);
            }
            rain.Bars.Clear();
            rain.Bars.AddRange(kept);

            if (rain.Bars.Count > 0 || pressed)
                next[slot] = rain;
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint) return;

            var cfg = ConfigService.Instance;
            if (cfg == null) return;
            var s = cfg.Settings;
            if (!s.RainingEnabled || !s.ShowHud || s.Rows == null || s.Rows.Count == 0)
                return;

            bool reverse = s.RainingReverse;
            bool vertical = s.VerticalLayout;
            // If the user toggled Reverse or Vertical Layout during this frame's UI
            // pass, wait for Update() to clear and rebuild _rains before drawing.
            if (reverse != _wasReverse || vertical != _wasVertical)
                return;

            // Same layout math as InputHud.OnGUI: keep in sync.
            float cell = Mathf.Max(8f, 56f * s.Scale);
            float spacing = Mathf.Max(0f, s.Spacing * s.Scale);
            float blockSpan = s.Rows.Count * cell + (s.Rows.Count - 1) * spacing;

            var row = reverse ? s.Rows[s.Rows.Count - 1] : s.Rows[0];
            float rowSpan = RowWidth(row, cell, spacing);
            float regionExtent = Mathf.Max(1f, s.RainingHeight * s.Scale);
            float gapPx = Mathf.Max(0f, s.RainingGap * s.Scale);

            Rect region;
            if (vertical)
            {
                float blockLeft = s.OffsetX;
                float blockRight = blockLeft + blockSpan;
                float regionLeft = reverse ? blockRight + gapPx : blockLeft - gapPx - regionExtent;
                float regionTop = Screen.height - s.OffsetY - rowSpan;
                region = new Rect(regionLeft, regionTop, regionExtent, rowSpan);
            }
            else
            {
                float blockTop = Screen.height - s.OffsetY - blockSpan;
                float blockBottom = Screen.height - s.OffsetY;
                float regionTop = reverse ? blockBottom + gapPx : blockTop - gapPx - regionExtent;
                region = new Rect(s.OffsetX, regionTop, rowSpan, regionExtent);
            }
            if (region.width <= 0f || region.height <= 0f)
                return;

            float fixedWidth = s.RainingWidth > 0f ? Mathf.Max(1f, s.RainingWidth * s.Scale) : 0f;
            int radius = Mathf.Max(0, Mathf.RoundToInt(s.RainingRadius * s.Scale));

            Color prev = GUI.color;
            GUI.BeginGroup(region);
            try
            {
                GUI.color = s.RainingColor;
                if (vertical)
                    DrawVerticalLayoutBars(row, cell, spacing, rowSpan, fixedWidth, radius, region.x);
                else
                    DrawHorizontalLayoutBars(row, cell, spacing, fixedWidth, radius, region.y);
            }
            finally
            {
                GUI.color = prev;
                GUI.EndGroup();
            }
        }

        private void DrawHorizontalLayoutBars(KeyRow row, float cell, float spacing,
            float fixedWidth, int radius, float regionScreenTop)
        {
            float cx = 0f; // key x relative to the region (region.x == rowX)
            for (int i = 0; i < row.Keys.Count; i++)
            {
                var e = row.Keys[i];
                float w = KeyWidth(e, cell, spacing);
                if (!e.Blank)
                {
                    if (e.Width == 1 && e.Dual)
                    {
                        Rain left, right;
                        // A dual key splits the configured bar width in two: each
                        // half bar is half the width and the two halves stay adjacent,
                        // their seam at the key's centre (auto width = key half,
                        // which gives the same result as before).
                        float halfW = fixedWidth > 0f ? fixedWidth * 0.5f : w * 0.5f;
                        float keyCenter = cx + w * 0.5f;
                        if (_rains.TryGetValue(SlotOf(e, 0), out left))
                            DrawVerticalBars(left, keyCenter - halfW * 0.5f, halfW, radius, regionScreenTop);
                        if (_rains.TryGetValue(SlotOf(e, 1), out right))
                            DrawVerticalBars(right, keyCenter + halfW * 0.5f, halfW, radius, regionScreenTop);
                    }
                    else
                    {
                        Rain rain;
                        if (_rains.TryGetValue(SlotOf(e, -1), out rain))
                            DrawVerticalBars(rain, cx + w * 0.5f, fixedWidth > 0f ? fixedWidth : w, radius, regionScreenTop);
                    }
                }
                cx += w;
                if (i < row.Keys.Count - 1)
                    cx += spacing;
            }
        }

        private void DrawVerticalLayoutBars(KeyRow row, float cell, float spacing,
            float rowSpan, float fixedThickness, int radius, float regionScreenLeft)
        {
            // Keys in a vertical column run bottom-to-top; region-local bottom is rowSpan.
            float cy = rowSpan;
            for (int i = 0; i < row.Keys.Count; i++)
            {
                var e = row.Keys[i];
                float h = KeyWidth(e, cell, spacing);
                cy -= h;
                if (!e.Blank)
                {
                    if (e.Width == 1 && e.Dual)
                    {
                        Rain bottom, top;
                        // Under 90° CCW rotation, Key1 is the bottom half (larger Y)
                        // and Key2 is the top half (smaller Y), meeting at keyCenterY.
                        float halfH = fixedThickness > 0f ? fixedThickness * 0.5f : h * 0.5f;
                        float keyCenterY = cy + h * 0.5f;
                        if (_rains.TryGetValue(SlotOf(e, 0), out bottom))
                            DrawHorizontalBars(bottom, keyCenterY + halfH * 0.5f, halfH, radius, regionScreenLeft);
                        if (_rains.TryGetValue(SlotOf(e, 1), out top))
                            DrawHorizontalBars(top, keyCenterY - halfH * 0.5f, halfH, radius, regionScreenLeft);
                    }
                    else
                    {
                        Rain rain;
                        if (_rains.TryGetValue(SlotOf(e, -1), out rain))
                            DrawHorizontalBars(rain, cy + h * 0.5f, fixedThickness > 0f ? fixedThickness : h, radius, regionScreenLeft);
                    }
                }
                if (i < row.Keys.Count - 1)
                    cy -= spacing;
            }
        }

        /// <summary>Draw one slot's vertical bars centered at <paramref name="centerX"/>
        /// (region-local x), clipped to the region by the enclosing BeginGroup.
        /// <paramref name="regionScreenTop"/> is the region's top edge in screen
        /// Y; bars store screen Y, the group draws region-local Y.
        /// Rounded bars are drawn as three non-overlapping bands — a rounded
        /// top cap, a plain whiteTexture middle and a rounded bottom cap — so
        /// the rounded-corner texture is baked once per (width, radius) instead
        /// of once per frame per bar height; per-frame height changes only move
        /// the caps. The bands tile into the exact silhouette of the old single
        /// per-height texture (same ShapeCoverage arcs, same radius clamping),
        /// and because they never overlap they never double-blend even with a
        /// semi-transparent bar colour.</summary>
        private void DrawVerticalBars(Rain rain, float centerX, float width, int radius, float regionScreenTop)
        {
            var bars = rain.Bars;
            for (int i = 0; i < bars.Count; i++)
            {
                var bar = bars[i];
                float h = bar.End - bar.Start;
                if (h <= 0f) continue;
                float top = bar.Start - regionScreenTop;
                float x = centerX - width * 0.5f;

                if (radius <= 0)
                {
                    GUI.DrawTexture(new Rect(x, top, width, h), Texture2D.whiteTexture);
                    continue;
                }

                // Same clamping as RoundedRectTextureCache.ClampRadius so the
                // geometry matches a full rounded rect exactly.
                int wInt = Mathf.Max(1, Mathf.RoundToInt(width));
                int hInt = Mathf.Max(1, Mathf.RoundToInt(h));
                int rad = Mathf.Max(0, Mathf.Min(radius, Mathf.Min(wInt, hInt) / 2));
                if (rad <= 0)
                {
                    GUI.DrawTexture(new Rect(x, top, width, h), Texture2D.whiteTexture);
                    continue;
                }

                float midH = h - 2 * rad;
                if (midH > 0f)
                    GUI.DrawTexture(new Rect(x, top + rad, width, midH), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(x, top, width, rad), RoundedRectTextureCache.GetEndCap(wInt, rad, true));
                GUI.DrawTexture(new Rect(x, top + h - rad, width, rad), RoundedRectTextureCache.GetEndCap(wInt, rad, false));
            }
        }

        /// <summary>Draw one slot's horizontal bars (Vertical Layout) centered at
        /// <paramref name="centerY"/> (region-local y). Rounded bars are tiled
        /// from a cached left cap, a plain whiteTexture middle band and a cached
        /// right cap so changing length never re-bakes textures.</summary>
        private void DrawHorizontalBars(Rain rain, float centerY, float thickness, int radius, float regionScreenLeft)
        {
            var bars = rain.Bars;
            for (int i = 0; i < bars.Count; i++)
            {
                var bar = bars[i];
                float len = bar.End - bar.Start;
                if (len <= 0f) continue;
                float left = bar.Start - regionScreenLeft;
                float y = centerY - thickness * 0.5f;

                if (radius <= 0)
                {
                    GUI.DrawTexture(new Rect(left, y, len, thickness), Texture2D.whiteTexture);
                    continue;
                }

                int wInt = Mathf.Max(1, Mathf.RoundToInt(len));
                int hInt = Mathf.Max(1, Mathf.RoundToInt(thickness));
                int rad = Mathf.Max(0, Mathf.Min(radius, Mathf.Min(wInt, hInt) / 2));
                if (rad <= 0)
                {
                    GUI.DrawTexture(new Rect(left, y, len, thickness), Texture2D.whiteTexture);
                    continue;
                }

                float midW = len - 2 * rad;
                if (midW > 0f)
                    GUI.DrawTexture(new Rect(left + rad, y, midW, thickness), Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(left, y, rad, thickness), RoundedRectTextureCache.GetHorizontalEndCap(hInt, rad, true));
                GUI.DrawTexture(new Rect(left + len - rad, y, rad, thickness), RoundedRectTextureCache.GetHorizontalEndCap(hInt, rad, false));
            }
        }

        /// <summary>Total width of one row: key widths plus the inter-key spacings.</summary>
        private static float RowWidth(KeyRow row, float cell, float spacing)
        {
            float w = 0f;
            for (int i = 0; i < row.Keys.Count; i++)
            {
                w += KeyWidth(row.Keys[i], cell, spacing);
                if (i < row.Keys.Count - 1)
                    w += spacing;
            }
            return w;
        }

        /// <summary>Width of one key unit: 1 cell, or n cells + (n-1) internal gaps
        /// (mirrors InputHud.KeyWidth).</summary>
        private static float KeyWidth(KeyEntry e, float cell, float spacing)
        {
            if (e.Width <= 1) return cell;
            return cell * e.Width + spacing * (e.Width - 1);
        }
    }
}
