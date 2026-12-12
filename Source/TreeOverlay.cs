using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace CanopyGhost
{
    /// <summary>
    /// Translucent canopies. Single-mesh trees that another mod (Better Trees' "Render trees over colonists")
    /// lifts above pawns are moved back below them, so pawns, weapons, carried things, animations, items and
    /// corpses under a tree are drawn by vanilla in full. Around the things standing under canopies in view
    /// (CanopyOverlay gives the area), every canopy tree reaching that area is drawn again, solid, into an
    /// offscreen picture of just that area, and the picture is laid over it above pawns at (1 - alpha) opacity.
    /// Within the area, where nothing is under a tree the picture matches the tree below it; things under any
    /// number of canopies show through the same (alpha). The picture is kept while the area, zoom and trees
    /// stay the same, until the trees have swayed a set amount (read from the wind
    /// manager's sway counter: less often in calm wind, more often at higher game speed, never while paused or
    /// with plant sway off). The sway of these trees is small (their top edges move a pixel or two), so the lag
    /// hardly shows. Zoomed out the same sway covers fewer pixels: past FarZoom the allowed sway grows with the
    /// zoom, and past NoSwayZoom the sway stays under a pixel and never causes a redraw. While the camera moves
    /// the picture is drawn at half resolution (redrawn sharp once the camera stops), and past FarZoom a picture
    /// that no longer covers the area is redrawn at most every MovingAreaFrames frames: for those few frames
    /// things newly under canopies at the view's edge show without the see-through layer. A margin past the visible edges was tried and dropped: it only made each redraw bigger.
    /// The planes of each canopy tree are recorded while vanilla prints it (Plant.Print: random offset, flip,
    /// size, snow overlay, wind payload), with the tree's own material rather than the texture atlas one, so the
    /// picture sways with the trees.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class TreeOverlay
    {
        // Where the canopy trees go back to (vanilla trees), and where the picture is laid (above where Better
        // Trees puts them, above pawns).
        private const AltitudeLayer TreeLayer = AltitudeLayer.Building;
        private const AltitudeLayer OverlayLayer = AltitudeLayer.PawnUnused;
        // In the picture a tree further south (in front) sits a little higher, so it wins the depth test.
        private const float SortSpan = 0.03f;
        // Cells added around the needed area when the picture is redrawn, so things moving a little stay inside
        // it and the picture can be kept.
        private const float RegionSlack = 2f;
        // Largest side of the picture in pixels.
        private const int MaxPictureSize = 4096;

        /// <summary>While the camera moves or zooms, draw the picture at half the set resolution (tests switch it).</summary>
        public static bool LowResWhileMoving = true;

        // The camera counts as moving for this many frames after it last moved or zoomed.
        private const int MovingFrames = 10;
        // While zooming, a picture made at up to this much other zoom is kept.
        private const float ZoomTolerance = 0.1f;

        // Resolution of the picture relative to the screen, and how much the trees may sway before it is redrawn:
        // the wind manager's sway counter grows by up to 1 per tick (strong wind), so this is frames of strong
        // wind at normal speed (settings).
        private static float Scale => Mathf.Clamp(CanopyGhostMod.Settings.resolution, 0.25f, 1f);
        private static float SwayTolerance => Mathf.Clamp(CanopyGhostMod.Settings.refreshFrames, 1, 10);

        // Camera size (half the view height in cells) past which redraws are thinned: the allowed sway grows in
        // proportion to the zoom, and while the camera moves an out-of-area picture is kept a few frames.
        private const float FarZoom = 30f;
        // Camera size from which the sway is under a pixel (a pixel or two at close zoom, about 40 px per cell).
        private const float NoSwayZoom = 60f;
        // Past FarZoom while the camera moves, frames between redraws for an area the picture does not cover.
        private const int MovingAreaFrames = 4;

        private static bool SwayFresh(float sway, float zoom)
        {
            if (zoom >= NoSwayZoom)
                return true;
            return Mathf.Abs(sway - pictureSway) < SwayTolerance * Mathf.Max(1f, zoom / FarZoom);
        }

        private static readonly AccessTools.FieldRef<WindManager, float> SwayHead =
            AccessTools.FieldRefAccess<WindManager, float>("plantSwayHead");
        private static float pictureSway;

        private static readonly HashSet<ThingDef> canopyDefs = new HashSet<ThingDef>();

        public static IEnumerable<ThingDef> CanopyDefs => canopyDefs;

        public static bool IsCanopyTree(ThingDef def) => canopyDefs.Contains(def);

        static TreeOverlay()
        {
            var harmony = new Harmony("ifchen0.canopyghost.overlay");
            harmony.Patch(AccessTools.Method(typeof(Plant), nameof(Plant.Print)),
                prefix: new HarmonyMethod(typeof(TreeOverlay), nameof(PrintPrefix)),
                postfix: new HarmonyMethod(typeof(TreeOverlay), nameof(PrintPostfix)),
                finalizer: new HarmonyMethod(typeof(TreeOverlay), nameof(PrintFinalizer)));
            harmony.Patch(AccessTools.Method(typeof(Graphic), nameof(Graphic.TryGetTextureAtlasReplacementInfo)),
                prefix: new HarmonyMethod(typeof(TreeOverlay), nameof(AtlasPrefix)));
            harmony.Patch(AccessTools.Method(typeof(Printer_Plane), nameof(Printer_Plane.PrintPlane)),
                prefix: new HarmonyMethod(typeof(TreeOverlay), nameof(PrintPlanePrefix)));
            harmony.Patch(AccessTools.Method(typeof(Plant), nameof(Plant.DeSpawn)),
                postfix: new HarmonyMethod(typeof(TreeOverlay), nameof(DeSpawnPostfix)));
            // Better Trees sets every tree's altitude again whenever its settings are applied.
            MethodInfo betterTrees = AccessTools.Method("BetterTrees.TextureAndSizeApplier:ApplyAltitudeLayerOverrides");
            if (betterTrees != null)
                harmony.Patch(betterTrees, postfix: new HarmonyMethod(typeof(TreeOverlay), nameof(BetterTreesPostfix)));
            Register(false);
        }

        public static void BetterTreesPostfix() => Register(true);

        // Takes over the single-mesh trees currently drawn above pawns. clear: the altitudes were just reset
        // (Better Trees with its setting off puts trees back below pawns, and they are no longer canopy trees).
        private static void Register(bool clear)
        {
            if (clear)
                canopyDefs.Clear();
            bool changed = false;
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.plant == null || !def.plant.IsTree || def.plant.maxMeshCount != 1 || def.graphicData == null
                    || def.altitudeLayer <= AltitudeLayer.Pawn)
                    continue;
                def.altitudeLayer = TreeLayer;
                canopyDefs.Add(def);
                changed = true;
            }
            if (changed || clear)
            {
                // Planes recorded under the old altitudes; the maps are reprinted below.
                records.Clear();
                quadsVersion++;
            }
            if ((changed || clear) && Verse.Current.ProgramState == ProgramState.Playing && Find.Maps != null)
            {
                foreach (Map map in Find.Maps)
                    map.mapDrawer.RegenerateEverythingNow();
            }
        }

        // ---- Recording the printed planes ----

        private struct Plane
        {
            public Vector3 center;
            public Vector2 size;
            public Material mat;
            public bool flipUv;
            public Color32[] colors;
            public float topBias;
            public float uvz;
        }

        private class Record
        {
            public Plant tree;
            // The game the tree was printed in: plants of an unloaded game still look spawned, and their map index
            // points into the new game's maps.
            public Game game;
            public readonly List<Plane> planes = new List<Plane>();
            // The planes before the current print, to tell whether the tree really changed.
            public readonly List<Plane> previous = new List<Plane>();
            // Built on first use: each plane's corners (lifted above pawns) and uvs with the wind payload.
            public Vector3[][] verts;
            public Vector3[][] uvs;
        }

        private static readonly Dictionary<int, Record> records = new Dictionary<int, Record>();
        private static Record printing;
        private static Material atlasSource;
        // Bumped whenever a tree's planes change, so cached batch meshes are redone.
        private static int quadsVersion;

        public static void PrintPrefix(Plant __instance)
        {
            if (!canopyDefs.Contains(__instance.def))
                return;
            int id = __instance.thingIDNumber;
            if (!records.TryGetValue(id, out Record r))
                records[id] = r = new Record();
            if (Time.frameCount != columnCycleFrame)
                UpdateColumnCycle();
            r.tree = __instance;
            r.game = Verse.Current.Game;
            r.previous.Clear();
            r.previous.AddRange(r.planes);
            r.planes.Clear();
            printing = r;
        }

        // Vanilla reprints every tree of a map section whenever anything in it changes (in a battle: blood,
        // corpses, dropped weapons, all the time). Only a tree that prints differently invalidates the picture.
        // A Print that throws skips the postfix: clear the printing state here too, or every plane printed next
        // (walls, floors...) would be recorded as this tree's. The partly recorded tree is dropped.
        public static Exception PrintFinalizer(Exception __exception)
        {
            if (__exception != null && printing != null)
            {
                printing.planes.Clear();
                printing.verts = null;
                quadsVersion++;
                printing = null;
                atlasSource = null;
            }
            return __exception;
        }

        public static void PrintPostfix()
        {
            Record r = printing;
            printing = null;
            atlasSource = null;
            if (r != null && !SamePlanes(r.previous, r.planes))
            {
                r.verts = null;
                quadsVersion++;
            }
        }

        // A canopy tree that leaves the map is not printed again, so its removal would go unnoticed.
        public static void DeSpawnPostfix(Plant __instance)
        {
            if (canopyDefs.Contains(__instance.def))
                quadsVersion++;
        }

        private static bool SamePlanes(List<Plane> a, List<Plane> b)
        {
            if (a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                Plane x = a[i], y = b[i];
                if (x.center != y.center || x.size != y.size || x.mat != y.mat || x.flipUv != y.flipUv
                    || x.topBias != y.topBias || x.uvz != y.uvz || !SameColors(x.colors, y.colors))
                    return false;
            }
            return true;
        }

        private static bool SameColors(Color32[] a, Color32[] b)
        {
            if (a == null || b == null)
                return a == b;
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b || a[i].a != b[i].a)
                    return false;
            }
            return true;
        }

        // Plant.Print swaps each material for its texture atlas version just before printing the plane.
        public static void AtlasPrefix(Material mat)
        {
            if (printing != null)
                atlasSource = mat;
        }

        public static void PrintPlanePrefix(Vector3 center, Vector2 size, Material mat, bool flipUv, Color32[] colors,
            ref float topVerticesAltitudeBias, float uvzPayload)
        {
            if (printing == null || mat == null)
                return;
            topVerticesAltitudeBias += ColumnTilt(printing.tree.Position.x);
            Material own = atlasSource ?? mat;
            atlasSource = null;
            printing.planes.Add(new Plane
            {
                center = center, size = size, mat = own, flipUv = flipUv,
                colors = colors != null ? (Color32[])colors.Clone() : null,
                topBias = topVerticesAltitudeBias, uvz = uvzPayload,
            });
        }

        // ---- Column tilts ----
        // Plant.Print puts the bottom of every grown tree at the same height above its cell (it clamps with the
        // size factor, not the plane size), so two big trees in one row with the same size range and almost the
        // same growth have nearly the same plane and z-fight in thin stripes where they overlap. Each column gets
        // its own small extra lift of the top edge, so overlapping neighbours always differ above the bottom.
        // A tilt, not a raised bottom: both planes still start at the same bottom height, so they meet only
        // there and never swap front and back halfway up the canopy (a raised bottom against a steeper, smaller
        // neighbour crossed at mid height). Trees of clearly different size keep vanilla's order (smaller in
        // front); the tilt only decides between nearly equal ones. The steps are shuffled (0, half, 1, half+1,
        // ...) so no direction is always in front and repeat only after the widest canopy. The largest tilt
        // stays far below the 0.1 lift itself, so a tree one row further north never catches up with the one
        // in front of it within a canopy height (0.1 / 0.011 = 9 cells).
        private const float ColumnStep = 0.001f;
        private const int MaxColumnCycle = 12;
        private static int columnCycle = 1;
        // Better Trees may set the sizes after this class starts or when its settings change, so the cycle is
        // worked out again on the first tree printed in a frame.
        private static int columnCycleFrame = -1;

        private static float ColumnTilt(int x)
        {
            int i = x % columnCycle;
            int level = (i % 2 == 0) ? i / 2 : (columnCycle + 1) / 2 + i / 2;
            return level * ColumnStep;
        }

        // Widest canopy plane in cells (drawSize x the largest size factor).
        private static void UpdateColumnCycle()
        {
            float widest = 1f;
            foreach (ThingDef def in canopyDefs)
                widest = Mathf.Max(widest, def.graphicData.drawSize.x * def.plant.visualSizeRange.max);
            columnCycle = Mathf.Clamp(Mathf.CeilToInt(widest), 1, MaxColumnCycle);
            columnCycleFrame = Time.frameCount;
        }

        // Drops records of trees no longer on a map of this game (destroyed, minified, left on a discarded map, or
        // from an earlier game); a tree spawned again is printed and recorded again.
        internal static void ForgetDespawned()
        {
            var dead = new List<int>();
            foreach (KeyValuePair<int, Record> kv in records)
            {
                if (!IsLive(kv.Value))
                    dead.Add(kv.Key);
            }
            foreach (int id in dead)
                records.Remove(id);
        }

        private static bool IsLive(Record r)
        {
            Plant t = r.tree;
            return t != null && r.game == Verse.Current.Game && !t.Destroyed && t.Spawned;
        }

        private static Game seenGame;

        // Called every frame: on a new game, forget everything from the old one.
        internal static void CheckGame()
        {
            if (seenGame == Verse.Current.Game)
                return;
            seenGame = Verse.Current.Game;
            ForgetDespawned();
            ReleasePicture();
            CanopyCache.Clear();
            quadsVersion++;
        }

        // ---- Batches: the trees of one frame, merged into one mesh per material ----

        private static readonly Vector2[] Uvs = { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) };
        private static readonly Vector2[] UvsFlipped = { new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f), new Vector2(0f, 0f) };
        private static readonly Color32[] DefaultColors = new Color32[4];

        private class Batch
        {
            public readonly List<(Record r, int plane)> quads = new List<(Record, int)>();
            public Mesh mesh;
            public readonly List<Vector3> verts = new List<Vector3>();
            public readonly List<Vector3> uvs = new List<Vector3>();
            public readonly List<Color32> colors = new List<Color32>();
            public readonly List<int> tris = new List<int>();
            // What the mesh was last built from: unchanged trees keep it (the wind only moves a shader value).
            public long signature;
            public int count = -1;
            public int version = -1;
        }

        private static readonly Dictionary<Material, Batch> batches = new Dictionary<Material, Batch>();
        private static readonly List<(Mesh mesh, Material mat)> toDraw = new List<(Mesh, Material)>();

        /// <summary>Trees in the picture in the latest frame that drew one, if that was this or the previous frame (tests).</summary>
        public static int DrawnLastFrame => drawnFrame >= Time.frameCount - 1 ? drawnCount : 0;
        private static int drawnCount;
        private static int drawnFrame = -1;

        /// <summary>Times the picture was rendered (tests: renders per frame).</summary>
        public static int RenderCount;

        /// <summary>Why the picture was redrawn, counted per reason (tests); index by <see cref="RedrawReasonNames"/>.</summary>
        public static readonly int[] RedrawReasons = new int[6];
        public static readonly string[] RedrawReasonNames = { "first", "area", "zoom", "trees reprinted", "sway", "sharpen after moving" };

        // The area the current picture covers (world x/z), the zoom it was made at and when.
        private static Rect pictureArea;
        private static float pictureZoom;
        private static int pictureFrame = -1000;
        private static int pictureVersion = -1;
        private static Map pictureMap;

        /// <summary>
        /// Lays the canopy picture over the given area (world x/z) this frame: redrawn when the area is not inside
        /// the current picture, the zoom or the trees changed, or the picture is older than the refresh setting.
        /// </summary>
        /// <param name="need">Area the picture must cover now (things under canopies, within the visible view).</param>
        internal static void DrawArea(Map map, Rect need)
        {
            Camera cam = Find.Camera;
            if (cam == null || !cam.orthographic)
                return;
            int frame = Time.frameCount;
            bool moving = CameraMoving(cam, frame);
            float zoom = cam.orthographicSize;
            bool zoomOk = moving ? Mathf.Abs(zoom - pictureZoom) <= ZoomTolerance * pictureZoom : Mathf.Approximately(zoom, pictureZoom);
            float sway = SwayHead(map.windManager);
            bool fresh = SwayFresh(sway, zoom);
            // Zoomed out and moving: a picture that no longer covers the area is kept for a few frames.
            bool areaOk = Contains(pictureArea, need) || moving && zoom > FarZoom && frame - pictureFrame < MovingAreaFrames;
            bool keep = picture != null && picture.IsCreated() && pictureMap == map && areaOk && zoomOk
                        && pictureVersion == quadsVersion && fresh
                        && Mathf.Approximately(pictureScale, Scale) && picturePixelHeight == cam.pixelHeight
                        // A low-resolution picture made while moving is redrawn once the camera stops.
                        && !(pictureLowRes && !moving);
            if (!keep)
            {
                int reason = picture == null || pictureMap != map ? 0 : !areaOk ? 1 : !zoomOk ? 2
                    : pictureVersion != quadsVersion ? 3 : !fresh ? 4 : 5;
                RedrawReasons[reason]++;
                Rect area = Rect.MinMaxRect(Mathf.Floor(need.xMin - RegionSlack), Mathf.Floor(need.yMin - RegionSlack),
                    Mathf.Ceil(need.xMax + RegionSlack), Mathf.Ceil(need.yMax + RegionSlack));
                int count = 0;
                foreach (Record r in records.Values)
                {
                    Plant t = r.tree;
                    if (!IsLive(r) || t.Map != map || !canopyDefs.Contains(t.def))
                        continue;
                    CanopyCache.FullQuad(t, out float cx, out float cz, out float half);
                    if (cx + half > area.xMin && cx - half < area.xMax && cz + half > area.yMin && cz - half < area.yMax && Add(r))
                        count++;
                }
                BuildBatches();
                if (toDraw.Count == 0)
                {
                    // Nothing to draw (e.g. only trees under Better Trees' cursor transparency): drop the old
                    // picture rather than lay it.
                    ReleasePicture();
                    return;
                }
                // The trees' version may have moved while building; remember the one the picture now matches.
                float scale = moving && LowResWhileMoving ? Mathf.Min(Scale, 0.5f) : Scale;
                if (Render(cam, area, scale))
                {
                    pictureLowRes = scale < Scale;
                    pictureScale = Scale;
                    picturePixelHeight = cam.pixelHeight;
                    pictureSway = sway;
                    pictureArea = area;
                    pictureZoom = cam.orthographicSize;
                    pictureFrame = frame;
                    pictureVersion = quadsVersion;
                    pictureMap = map;
                    drawnCount = count;
                }
                toDraw.Clear();
            }
            drawnFrame = frame;
            LayPicture();
        }

        private static float pictureScale;
        private static int picturePixelHeight;
        private static Vector3 lastCamPos;
        private static float lastZoom;
        private static int movedFrame = -1000;
        private static int checkedFrame = -1;
        private static bool pictureLowRes;

        private static bool CameraMoving(Camera cam, int frame)
        {
            if (checkedFrame != frame)
            {
                // Only a change since the previous frame is movement; after a gap (no picture needed meanwhile)
                // the position is just taken as the new reference.
                bool continuous = checkedFrame == frame - 1;
                checkedFrame = frame;
                Vector3 pos = cam.transform.position;
                if (continuous && ((pos - lastCamPos).sqrMagnitude > 1e-6f || !Mathf.Approximately(cam.orthographicSize, lastZoom)))
                    movedFrame = frame;
                lastCamPos = pos;
                lastZoom = cam.orthographicSize;
            }
            return frame - movedFrame < MovingFrames;
        }

        private static bool Contains(Rect outer, Rect inner)
        {
            return inner.xMin >= outer.xMin && inner.xMax <= outer.xMax && inner.yMin >= outer.yMin && inner.yMax <= outer.yMax;
        }

        private static bool Add(Record r)
        {
            if (r.planes.Count == 0)
                return false;
            if (r.verts == null)
                Build(r);
            bool added = false;
            for (int i = 0; i < r.planes.Count; i++)
            {
                Material m = r.planes[i].mat;
                // Better Trees' cursor transparency: already see-through, keep it out of the picture.
                if (m.shader == ShaderDatabase.Mote)
                    continue;
                if (!batches.TryGetValue(m, out Batch b))
                    batches[m] = b = new Batch();
                b.quads.Add((r, i));
                added = true;
            }
            return added;
        }

        private static void BuildBatches()
        {
            foreach (KeyValuePair<Material, Batch> kv in batches)
            {
                Batch b = kv.Value;
                if (b.quads.Count == 0)
                    continue;
                long signature = 0;
                foreach ((Record r, int i) in b.quads)
                {
                    long h = r.tree.thingIDNumber * 8L + i;
                    signature += h * 2654435761L ^ (h << 17);
                }
                if (b.mesh == null || b.count != b.quads.Count || b.signature != signature || b.version != quadsVersion)
                {
                    b.count = b.quads.Count;
                    b.signature = signature;
                    b.version = quadsVersion;
                    Fill(b);
                }
                b.quads.Clear();
                toDraw.Add((b.mesh, kv.Key));
            }
        }

        private static void Fill(Batch b)
        {
            b.verts.Clear();
            b.uvs.Clear();
            b.colors.Clear();
            b.tris.Clear();
            foreach ((Record r, int i) in b.quads)
            {
                int v = b.verts.Count;
                b.verts.AddRange(r.verts[i]);
                b.uvs.AddRange(r.uvs[i]);
                b.colors.AddRange(r.planes[i].colors ?? DefaultColors);
                b.tris.Add(v);
                b.tris.Add(v + 1);
                b.tris.Add(v + 2);
                b.tris.Add(v);
                b.tris.Add(v + 2);
                b.tris.Add(v + 3);
            }
            if (b.mesh == null)
                b.mesh = new Mesh { name = "CanopyPicture", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            b.mesh.Clear();
            b.mesh.SetVertices(b.verts);
            b.mesh.SetUVs(0, b.uvs);
            b.mesh.SetColors(b.colors);
            b.mesh.SetTriangles(b.tris, 0);
            b.mesh.RecalculateBounds();
        }

        private static void Build(Record r)
        {
            int n = r.planes.Count;
            r.verts = new Vector3[n][];
            r.uvs = new Vector3[n][];
            float lift = OverlayLayer.AltitudeFor() - TreeLayer.AltitudeFor();
            float sort = SortSpan * (1f - r.tree.Position.z / (float)Mathf.Max(1, r.tree.Map.Size.z));
            for (int i = 0; i < n; i++)
            {
                Plane p = r.planes[i];
                Vector3 c = p.center;
                c.y += lift + sort;
                r.verts[i] = new[]
                {
                    c + new Vector3(-0.5f * p.size.x, 0f, -0.5f * p.size.y),
                    c + new Vector3(-0.5f * p.size.x, p.topBias, 0.5f * p.size.y),
                    c + new Vector3(0.5f * p.size.x, p.topBias, 0.5f * p.size.y),
                    c + new Vector3(0.5f * p.size.x, 0f, -0.5f * p.size.y),
                };
                Vector2[] src = p.flipUv ? UvsFlipped : Uvs;
                r.uvs[i] = new Vector3[4];
                for (int j = 0; j < 4; j++)
                    r.uvs[i][j] = new Vector3(src[j].x, src[j].y, p.uvz);
            }
            quadsVersion++;
        }

        // ---- The picture ----

        private static RenderTexture picture;
        private static Mesh quad;
        private static Material quadMat;

        /// <summary>The offscreen picture (tests read it).</summary>
        public static RenderTexture Picture => picture;

        // Renders the batches (the trees' own materials, solid, depth-tested so the nearer tree wins) into a
        // picture of the area, at the screen's pixel density times the resolution setting.
        private static bool Render(Camera cam, Rect area, float scale)
        {
            float pixelsPerCell = cam.pixelHeight / (2f * cam.orthographicSize) * scale;
            int w = Mathf.Clamp(Mathf.CeilToInt(area.width * pixelsPerCell), 16, MaxPictureSize);
            int h = Mathf.Clamp(Mathf.CeilToInt(area.height * pixelsPerCell), 16, MaxPictureSize);
            if (picture != null)
                RenderTexture.ReleaseTemporary(picture);
            picture = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);

            // Drawn from a camera's OnPostRender like vanilla's pawn cache: immediate drawing into a texture
            // outside a camera render does nothing on 1.7.
            Camera offscreen = PictureCamera.Get();
            Vector3 camPos = cam.transform.position;
            offscreen.transform.position = new Vector3(area.center.x, camPos.y, area.center.y);
            offscreen.transform.rotation = cam.transform.rotation;
            offscreen.orthographicSize = area.height / 2f;
            offscreen.aspect = area.width / area.height;
            offscreen.nearClipPlane = cam.nearClipPlane;
            offscreen.farClipPlane = cam.farClipPlane;
            PictureCamera.items = toDraw;
            offscreen.SetTargetBuffers(picture.colorBuffer, picture.depthBuffer);
            offscreen.Render();
            offscreen.targetTexture = null;
            PictureCamera.items = null;
            RenderCount++;

            float y = OverlayLayer.AltitudeFor() + SortSpan + 0.15f;
            if (quad == null)
            {
                quad = new Mesh { name = "CanopyPictureQuad" };
                quad.SetVertices(new List<Vector3> { Vector3.zero, Vector3.zero, Vector3.zero, Vector3.zero });
                quad.SetUVs(0, new List<Vector2> { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) });
                quad.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            }
            quad.SetVertices(new List<Vector3>
            {
                new Vector3(area.xMin, y, area.yMin), new Vector3(area.xMin, y, area.yMax),
                new Vector3(area.xMax, y, area.yMax), new Vector3(area.xMax, y, area.yMin),
            });
            quad.RecalculateBounds();
            return true;
        }

        private static void ReleasePicture()
        {
            if (picture != null)
                RenderTexture.ReleaseTemporary(picture);
            picture = null;
            pictureMap = null;
        }

        // Lays the current picture on its world-space quad above pawns.
        private static void LayPicture()
        {
            if (picture == null || quad == null)
                return;
            // Mote's queue (3000) sits above the map's transparent queue (2900), so the picture would cover
            // overlays drawn higher up in that queue (e.g. Quiet Wonders cloud shadows) whatever their altitude.
            // In the trees' own queue it is sorted by altitude like the trees it stands in for.
            if (quadMat == null)
                quadMat = new Material(ShaderDatabase.Mote) { name = "CanopyPicture", renderQueue = ShaderDatabase.Transparent.renderQueue };
            quadMat.mainTexture = picture;
            quadMat.color = new Color(1f, 1f, 1f, 1f - CanopyGhostMod.Settings.alpha);
            Graphics.DrawMesh(quad, Matrix4x4.identity, quadMat, 0);
        }
    }

    /// <summary>Inactive camera that draws the canopy batches into its target texture when rendered.</summary>
    public class PictureCamera : MonoBehaviour
    {
        internal static List<(Mesh mesh, Material mat)> items;
        private static Camera camera;

        internal static Camera Get()
        {
            if (camera != null)
                return camera;
            var go = new GameObject("CanopyPictureCamera", typeof(Camera));
            go.SetActive(false);
            go.AddComponent<PictureCamera>();
            DontDestroyOnLoad(go);
            camera = go.GetComponent<Camera>();
            camera.orthographic = true;
            camera.cullingMask = 0;
            camera.clearFlags = CameraClearFlags.Color;
            camera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            camera.useOcclusionCulling = false;
            camera.renderingPath = RenderingPath.Forward;
            return camera;
        }

        public void OnPostRender()
        {
            if (items == null)
                return;
            foreach ((Mesh mesh, Material mat) in items)
            {
                if (mat.SetPass(0))
                    Graphics.DrawMeshNow(mesh, Matrix4x4.identity);
            }
        }
    }
}
