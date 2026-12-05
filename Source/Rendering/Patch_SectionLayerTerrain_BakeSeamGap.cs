using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 接缝「黑洞格」垫底烘焙（2026-12-03，修「六边形地图之间露出黑色虚空」）。
    ///
    /// 【现象】沿六边形接缝有一条 1–2 格宽的深棕/近黑锯齿带，只在聚焦某张图时出现。
    ///
    /// 【成因（2026-12-03 实机 + 反编译确认）】
    /// 1. 绘制顺序：`Map.MapUpdate()` 只画当前图（`mapDrawer.DrawMapMesh()`），邻图是之后
    ///    `MapInterfaceUpdate → MapComponentUtility.MapComponentOnDraw` 才画的，**邻图画在当前图之上**；
    ///    因此邻图内容能否出图，取决于当前图那一格有没有更近的不透明地形。
    /// 2. 当前图多边形外铺 `RimExodus_Void`（`dontRender`），那些格当前图**什么都不画**。
    /// 3. 于是这些格只剩邻图画过来的一层；而邻图若在那里是**水面**，`TerrainWater` 的
    ///    `roughFade`（宽窄由 `_AlphaAddTex` 噪声决定）会把边缘 alpha 拉低、且水面本身
    ///    `depthTest=false/透明`，背后没有任何不透明内容 → 露出相机清色 = 黑带。
    ///    同一条缝若邻居是陆地，那块不透明，就看不出来——所以只有「本图 void + 邻图水面」的薄带会黑。
    ///
    /// 【做法】不动地形数据、不新建网格、不改玩法：在 `SectionLayer_Terrain.Regenerate` 前后做一次
    /// **临时地形替换**——把本段里「是 void、且没有任何邻图用**非水面实体地形**盖住它」的格，
    /// 临时写成邻图对应格的地形（水面也照抄——正好给水面边缘渐隐垫一层同材质、同位置的底），
    /// 让原版把 mesh 按那块材质烘焙出来，随后立即还原成 void。
    ///
    /// 这样那些格由**当前图自己的 terrain 层**画出邻图那块地形，走引擎既有绘制路径。
    /// 不能改用自建 Mesh 提交：1.7/Waylith 下从 `MapComponentDraw` 新提交的网格不出图
    /// （`Mesh.SetVertices` 系列 vertexCount 恒 0；改用 `mesh.vertices` 属性写进去后 `vertexCount` 正常、
    /// 画面仍无像素），见 `_attic/SeamlessSeamGapFill.experimental-v3-20261203.cs`。
    ///
    /// 【为什么不改地形】地形是玩法权威（通行/建造/存档）。这里只在 `Regenerate` 的调用栈内临时改
    /// `topGrid`，Postfix 立即还原，不刷 PathGrid、不标 dirty、不影响存档。同款手法在本仓库有先例
    /// （`RimWorldWaves/Source/SnowMirrorPatch.cs` 在 Regenerate 前后临时写雪深）。
    ///
    /// 【覆盖范围】只处理「void 且没有被非水实体地形盖住」的格：
    /// - 有邻图陆地盖住 → 不动（邻图那层本来就不透明）；
    /// - 只有邻图水面盖住 → 垫同款水面（消除水边渐隐露底）；
    /// - 谁都没盖住（多边形两端投影残差造成的真空洞，用户 2026-12-03 指出）→ 垫最近邻陆地兜底。
    /// void 深处（远离接缝、邻图方形也覆盖不到的角落）不动。
    /// </summary>
    /// <summary>
    /// 注意：**不要**给它挂 `[HarmonyPatch]`。本模组用 `harmony.PatchAll()`，而 PatchAll 在某个类
    /// 绑定失败时会把后面的类整段跳过（REF 后端只绑到 205 个方法，legacy 217 —— 2026-12-04 实测）。
    /// 这个补丁是修接缝黑带的唯一实现，必须由 <see cref="RimExodusMod.RegisterManualPatches"/>
    /// 手动绑定，绑定成功会打 `Manual patch bound: SectionLayer_Terrain.Regenerate`。
    /// </summary>
    internal static class Patch_SectionLayerTerrain_BakeSeamGap
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors = new List<SeamlessTileGraph.NeighborInfo>();
        private static TerrainDef voidDef;
        private static TerrainDef landFallback;
        private static bool announced;

        private static TerrainDef LandFallback
            => landFallback ??= DefDatabase<TerrainDef>.GetNamedSilentFail("Gravel");

        /// <summary>整图"最近真实地形"缓存（2026-12-05）：每个 void 格取本图最近的非 void 地形。</summary>
        private static Map nearestMap;
        private static TerrainDef[] nearestGrid;
        private static int nearestBuiltTick = -99999;
        private static readonly Queue<IntVec3> bfsQueue = new Queue<IntVec3>();

        internal static void Prefix(SectionLayer_Terrain __instance, out List<KeyValuePair<int, TerrainDef>> __state)
        {
            __state = null;
            if (!announced)
            {
                announced = true;
                Log.Warning("[RimExodus] seam-gap build 2026-12-04g active (bake 补丁已挂载).");
            }

            try
            {
                var map = mapRef(__instance);
                var section = sectionRef(__instance);
                if (map?.terrainGrid == null || section == null) return;
                if (voidDef == null) voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;

                var topGrid = map.terrainGrid.topGrid;
                var indices = map.cellIndices;
                neighbors.Clear();
                SeamlessTileGraph.PopulateNeighbors(map, neighbors);
                // 2026-12-05：即使邻图表暂时为空也继续。读档时"全部图层重建"可能早于邻接登记，
                // 旧代码在这里 return，接缝带就一直没人填（之后不一定会再重建）——用本图最近地形表兜底。
                // 口袋图/未接入层的地图没有邻图，也只会填到本图方形内的 void 环，相机夹在方框内看不见。

                List<KeyValuePair<int, TerrainDef>> changed = null;
                foreach (var cell in section.CellRect)
                {
                    var index = indices.CellToIndex(cell);
                    if (index < 0 || index >= topGrid.Length) continue;
                    if (topGrid[index] != voidDef) continue;
                    if (!TryGetBackdropTerrain(cell, __instance, map, out var backdrop)) continue;
                    changed ??= new List<KeyValuePair<int, TerrainDef>>();
                    changed.Add(new KeyValuePair<int, TerrainDef>(index, topGrid[index]));
                    topGrid[index] = backdrop;
                }


                if (!announced)
                {
                    announced = true;
                    Log.Message("[RimExodus] 接缝空洞垫底补丁已生效（SeamGap bake active）");
                }

                __state = changed;
            }
            catch (System.Exception ex)
            {
                nearestMap = null;
                nearestGrid = null;
                Log.WarningOnce("[RimExodus] BakeSeamGap prefix failed: " + ex, 0x5ea1f12);
            }
        }

        internal static void Postfix(List<KeyValuePair<int, TerrainDef>> __state, SectionLayer_Terrain __instance)
        {
            if (__state == null) return;
            try
            {
                var topGrid = mapRef(__instance)?.terrainGrid?.topGrid;
                if (topGrid == null) return;
                for (var i = 0; i < __state.Count; i++)
                {
                    var entry = __state[i];
                    if (entry.Key >= 0 && entry.Key < topGrid.Length) topGrid[entry.Key] = entry.Value;
                }
            }
            catch (System.Exception ex)
            {
                Log.WarningOnce("[RimExodus] BakeSeamGap postfix failed: " + ex, 0x5ea1f13);
            }
        }


        /// <summary>
        /// 整图最近真实地形（多源 BFS，2026-12-05）。地图方形内每个 void 格都取本图最近的非 void 地形，
        /// 因此**每张图的整个方形都会被填满**；相邻地图的方形拼接起来覆盖整个视野，视野内不再出现虚空。
        /// 缓存 600 tick（地形变化很少；边界附近地形变化最多 24 秒后生效）。
        /// </summary>
        private static void EnsureNearestGrid(Map map)
        {
            if (map?.terrainGrid == null) return;
            var tick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            if (nearestMap == map && nearestGrid != null && tick - nearestBuiltTick < 600) return;
            nearestMap = map;
            nearestBuiltTick = tick;
            var n = map.cellIndices.NumGridCells;
            if (nearestGrid == null || nearestGrid.Length != n) nearestGrid = new TerrainDef[n];
            else System.Array.Clear(nearestGrid, 0, n);
            var topGrid = map.terrainGrid.topGrid;
            bfsQueue.Clear();
            for (var i = 0; i < n && i < topGrid.Length; i++)
            {
                var def = topGrid[i];
                if (def == null || def.dontRender) continue;
                nearestGrid[i] = def;
                bfsQueue.Enqueue(map.cellIndices.IndexToCell(i));
            }
            while (bfsQueue.Count > 0)
            {
                var c = bfsQueue.Dequeue();
                var idx = map.cellIndices.CellToIndex(c);
                if (idx < 0 || idx >= n) continue;
                var def = nearestGrid[idx];
                if (def == null) continue;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var x = c.x + dx;
                    var z = c.z + dz;
                    if (x < 0 || z < 0 || x >= map.Size.x || z >= map.Size.z) continue;
                    var k = map.cellIndices.CellToIndex(new IntVec3(x, 0, z));
                    if (k < 0 || k >= n || nearestGrid[k] != null) continue;
                    nearestGrid[k] = def;
                    bfsQueue.Enqueue(new IntVec3(x, 0, z));
                }
            }
        }

        private static TerrainDef NearestTerrainInMap(Map map, IntVec3 cell)
        {
            EnsureNearestGrid(map);
            if (nearestGrid == null || nearestMap != map) return null;
            var idx = map.cellIndices.CellToIndex(cell);
            return idx >= 0 && idx < nearestGrid.Length ? nearestGrid[idx] : null;
        }

        /// <summary>
        /// 这个 void 格垫什么：邻图实体地形 → 邻图水面 → 本图最近真实地形（水就水、陆就陆）→ 不垫。
        /// </summary>
        private static bool TryGetBackdropTerrain(IntVec3 cell, SectionLayer_Terrain layer, Map hostMap, out TerrainDef backdrop)
        {
            backdrop = null;
            TerrainDef waterCover = null;
            TerrainDef solidCover = null;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var neighbor = neighbors[i];
                var neighborMap = neighbor.map;
                if (neighborMap == null || neighborMap.Disposed) continue;
                var local = new IntVec3(cell.x - neighbor.offset.x, 0, cell.z - neighbor.offset.z);
                if (!local.InBounds(neighborMap)) continue;
                var def = neighborMap.terrainGrid.TerrainAt(local);
                if (def == null || def.dontRender || def == voidDef) continue;
                if (def.IsWater) { waterCover ??= def; continue; }
                solidCover ??= def;
            }
            // 2026-12-05：只填「邻图在这一格确实盖住」的格。不再用"本图最近地形"兜底——
            // 每张图会用自己的地表去填自己方形里的 void，接缝带落在邻图方形里时就被邻图填成陆地
            //（用户实测的"海缝变陆地/暗带"）。没人覆盖的格交给聚焦图自己的补丁/补画。
            backdrop = solidCover ?? waterCover;
            return backdrop != null;
        }

    }
}
