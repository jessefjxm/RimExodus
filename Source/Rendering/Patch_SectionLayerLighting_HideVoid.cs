using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 把「空洞地形」(`RimExodus_Void`) 上的**光照覆盖层 quad** 剔掉。
    ///
    /// 【现象】地块多边形以外那一圈 void，在屏幕上是一条**近黑带**（用户 2026-12-04 报的「地图方框边界上的黑带 + 亮线」）。
    /// 实测（座位、海边存档、可信机位 `(8,170)`）：只关 `SectionLayer_LightingOverlay` 的绘制，
    /// 视野内纯黑像素从 224,551 掉到 **356**；补画/垫底/雾/雪/阴影逐个开关都做不到这一点。
    ///
    /// 【成因】`SectionLayer_LightingOverlay.Regenerate` 会给整段（含 void 格）铺光照 quad；
    /// void 格没有正常地形与发光数据，顶点色算出来是「全黑 alpha≈1」，而下面又没有不透明地形接着，
    /// 于是整片近黑。地形网格边缘的加色混合（`TerrainFadeRough` 的 `_AlphaAddTex`）压在这块黑上，
    /// 就成了「地图真边界上的一条亮线」。
    ///
    /// 【做法】Regenerate 之后，把「四角全是 dontRender 地形」的 quad 从子网格里删掉：
    /// `LayerSubMesh` 的 verts/tris/colors（以及存在时的 uvs/normals）按同一份索引表重建。
    /// 只动光照层，地形/水面/物件层一律不碰；整段都删空时直接把子网格 `disabled`。
    ///
    /// 手动绑定：本模组不允许 `PatchAll()`（见 AGENTS.md 第 13 条）。
    /// </summary>
    internal static class Patch_SectionLayerLighting_HideVoid
    {
        private static TerrainDef voidDef;
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");
        private static CellIndices indices;
        private static Map lastMap;
        private static bool broken;

        private static readonly List<Vector3> keepVerts = new List<Vector3>();
        private static readonly List<Color32> keepColors = new List<Color32>();
        private static readonly List<Vector3> keepUvs = new List<Vector3>();
        private static readonly List<Vector3> keepUvs2 = new List<Vector3>();
        private static readonly List<Vector3> keepNormals = new List<Vector3>();
        private static readonly List<int> keepTris = new List<int>();
        private static readonly int[] remap = new int[0];

        private static void Postfix(SectionLayer_LightingOverlay __instance)
        {
            if (broken) return;
            if (RimExodusMod.Settings != null && !RimExodusMod.Settings.hideVoidLighting) return;

            try
            {
                var map = mapRef(__instance);
                if (map?.terrainGrid == null) return;
                voidDef ??= DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;
                if (map != lastMap) { lastMap = map; indices = map.cellIndices; }

                var subs = __instance.subMeshes;
                if (subs == null) return;
                for (var s = 0; s < subs.Count; s++)
                {
                    var sub = subs[s];
                    if (sub?.verts == null || sub.tris == null) continue;
                    if (sub.verts.Count == 0 || sub.tris.Count == 0 || sub.disabled) continue;
                    TrimSubMesh(map, sub);
                }
            }
            catch (Exception ex)
            {
                broken = true;
                Log.Warning("[RimExodus] hide-void-lighting disabled: " + ex);
            }
        }

        /// <summary>
        /// 按**三角形**过滤（不假设 quad 布局）：三角形重心落在 dontRender 格上就丢掉。
        /// 只重建 tris，顶点/颜色/UV 原样保留——改动面最小，任何网格布局都适用。
        /// </summary>
        private static void TrimSubMesh(Map map, LayerSubMesh sub)
        {
            var verts = sub.verts;
            var tris = sub.tris;
            if (verts == null || tris == null || tris.Count < 3) return;

            var topGrid = map.terrainGrid.topGrid;
            var keep = keepTris;
            keep.Clear();
            var dropped = 0;
            for (var t = 0; t + 2 < tris.Count; t += 3)
            {
                var a = tris[t]; var b = tris[t + 1]; var c = tris[t + 2];
                if (a < 0 || b < 0 || c < 0 || a >= verts.Count || b >= verts.Count || c >= verts.Count) continue;
                var cx = (verts[a].x + verts[b].x + verts[c].x) / 3f;
                var cz = (verts[a].z + verts[b].z + verts[c].z) / 3f;
                var ix = Mathf.FloorToInt(cx);
                var iz = Mathf.FloorToInt(cz);
                if (ix >= 0 && iz >= 0 && ix < map.Size.x && iz < map.Size.z)
                {
                    var index = indices.CellToIndex(new IntVec3(ix, 0, iz));
                    if (index >= 0 && index < topGrid.Length && topGrid[index] == voidDef)
                    {
                        dropped++;
                        continue;
                    }
                }
                keep.Add(a); keep.Add(b); keep.Add(c);
            }

            if (dropped == 0) return;
            if (keep.Count == 0)
            {
                sub.disabled = true;
                return;
            }

            tris.Clear();
            tris.AddRange(keep);
            sub.finalized = false;
            sub.FinalizeMesh(MeshParts.Tris);
        }

        private static int Remap(List<int> table, int vertex) => vertex >= 0 && vertex < table.Count ? table[vertex] : -1;
    }
}
