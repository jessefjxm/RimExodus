using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 接缝带沉浸开关（2026-08）：在原版 PlaySettings 全局控制条（右下角地图视图 toggle 行）追加
    /// 一个 toggle，控制 <see cref="RimExodusSettings.seamExitBandEnabled"/>。
    ///
    /// 语义（用户定夺，勿回退）：
    /// - 开（默认）= 现状：浅绿撤离带 + 接缝中心划线显示，允许从接缝带撤离成大地图远行队
    ///   （征召踩带、JobGiver_ExitMap、组队界面出口）。
    /// - 关 = 沉浸模式（拍视频/截图等）：隐藏全部接缝带视觉，并**同步禁用一切经接缝带的原生
    ///   离场成远行队**——隐藏后若仅藏视觉，玩家误点接缝带仍会被撤离，比"看不见边线"严重得多。
    ///   跨缝步行/跨图下令/传送**不受影响**；NPC 撤离链（逃窜动物/游荡兜底/追击）不门控
    ///   （门控会造成追兵消失、动物滞留）。关闭时组队组不出队属预期（裁切图原生出口全 void），
    ///   此模式不为正常游玩设计。
    ///
    /// 实现门控的消费点统一走 <see cref="SeamExitBandGating.Enabled"/>：
    /// - <see cref="Patches_ExitMapGrid"/>（MapUsesExitGrid / Rebuild / SeamOutline）；
    /// - <see cref="Patches_RCellFinder"/> 三个出口重定向 Prefix。
    /// </summary>
    [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
    [StaticConstructorOnStartup]
    static class Patch_PlaySettings_SeamBandToggle
    {
        private static Texture2D _icon;

        // 资产字段必须经 StaticConstructorOnStartup 加载（主线程约束 + 消 Verse 启动分析器
        // 警告）。首版把赋值放无特性且无人引用的嵌套 StaticInit 里 = _icon 恒 null、
        // toggle 从未显示过的潜伏 bug（2026-08 修警告时发现）。
        static Patch_PlaySettings_SeamBandToggle()
        {
            _icon = ContentFinder<Texture2D>.Get("UI/Commands/RimExodus_SeamBandToggle", reportFailure: false);
        }

        static void Postfix(WidgetRow row, bool worldView)
        {
            if (worldView || row == null) return;
            if (RimExodusMod.Settings == null) return;
            // 只在无缝地图上有意义（普通图无接缝带可藏）。
            var map = Find.CurrentMap;
            if (map == null || !SeamlessEdgeCells.HasSeamEdge(map)) return;

            if (_icon == null) return; // 资源缺失时不出按钮，不红字。
            row.ToggleableIcon(
                ref RimExodusMod.Settings.seamExitBandEnabled,
                _icon,
                "RimExodus_SeamBandToggleTooltip".Translate(),
                SoundDefOf.Mouseover_ButtonToggle);
        }
    }

    /// <summary>
    /// 接缝带沉浸开关的门控读取口（seamExitBandEnabled，默认 true）。
    /// 设置对象缺失（极早期调用）时按默认开启处理。
    /// </summary>
    internal static class SeamExitBandGating
    {
        internal static bool Enabled => RimExodusMod.Settings?.seamExitBandEnabled ?? true;
    }

    /// <summary>
    /// 隐藏无人的殖民者栏分组开关（2026-08，默认关 = 殖民者栏原生行为）：与接缝带开关同族的
    /// PlaySettings 全局控制条 toggle。开启后殖民者栏不画"无玩家 pawn 的非玩家家地图"空分组框
    /// （过滤实现在 Patches_Dormancy 的 ColonistBar patch，门控走 <see cref="HideEmptyColonistBarGroups"/>）。
    /// ToggleableIcon 走 ref 无回调，切换前后自行比较字段值并 MarkColonistsDirty 触发立即重算。
    /// 不设 HasSeamEdge 门——殖民者栏与接缝无关，任何局都可用。
    /// </summary>
    [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
    [StaticConstructorOnStartup]
    static class Patch_PlaySettings_ColonistBarToggle
    {
        private static Texture2D _icon;

        static Patch_PlaySettings_ColonistBarToggle()
        {
            _icon = ContentFinder<Texture2D>.Get("UI/Commands/RimExodus_ColonistBarToggle", reportFailure: false)
                ?? ContentFinder<Texture2D>.Get("UI/Commands/RimExodus_SeamBandToggle", reportFailure: false);
        }

        static void Postfix(WidgetRow row, bool worldView)
        {
            if (worldView || row == null) return;
            if (RimExodusMod.Settings == null) return;
            if (_icon == null) return;

            // 无边世界模式会自动打开这项过滤（见 HideEmptyColonistBarGroups.AutoInEndlessWorld）。
            // 图标按"实际是否生效"绘制，点掉时关掉自动来源；否则会画成一个被 OR 覆盖、
            // 点了没反应的死开关。
            var auto = HideEmptyColonistBarGroups.AutoInEndlessWorld;
            var now = HideEmptyColonistBarGroups.Enabled;
            var next = now;
            row.ToggleableIcon(
                ref next,
                _icon,
                "RimExodus_ColonistBarToggleTooltip".Translate(),
                SoundDefOf.Mouseover_ButtonToggle);
            if (next == now) return;

            if (auto)
            {
                // 自动来源占着：点掉 = 关掉自动来源；显式开关同步成同一状态，
                // 免得两个来源互相顶回来、下一次点击又"没反应"。
                RimExodusMod.Settings.hideEmptyMapGroups = false;
                RimExodusMod.Settings.hideEmptyColonistBarGroups = next;
            }
            else
            {
                RimExodusMod.Settings.hideEmptyColonistBarGroups = next;
            }
            Find.ColonistBar?.MarkColonistsDirty();
        }
    }

    /// <summary>
    /// 隐藏无人的殖民者栏分组的唯一门控与空组判定。
    ///
    /// 来源（2026-12 合并，不再有第二套过滤分支）：
    /// - 显式开关 <see cref="RimExodusSettings.hideEmptyColonistBarGroups"/>（本体 2026-08，
    ///   PlaySettings 全局控制条 toggle，默认关）；
    /// - 自动开启 <see cref="RimExodusSettings.hideEmptyMapGroups"/>（无边世界页，默认开、
    ///   受总开关门控）：它的作用只是把本过滤在无边世界模式下替玩家打开。
    /// 设置对象缺失（极早期调用）时按各自的默认值处理。
    /// </summary>
    internal static class HideEmptyColonistBarGroups
    {
        /// <summary>PlaySettings 控制条上的显式开关（默认 false = 原生行为）。</summary>
        internal static bool Explicit => RimExodusMod.Settings?.hideEmptyColonistBarGroups ?? false;

        /// <summary>无边世界页的"自动开启"（hideEmptyMapGroups，默认 true、受总开关门控）。</summary>
        internal static bool AutoInEndlessWorld =>
            EndlessWorld.Enabled && (RimExodusMod.Settings?.hideEmptyMapGroups ?? true);

        /// <summary>实际生效值：显式开关或无边世界自动开启。所有过滤点只读这一个口。</summary>
        internal static bool Enabled => Explicit || AutoInEndlessWorld;

        /// <summary>
        /// 查看空邻图时连当前图一起隐藏（hideCurrentEmptyMapGroup，默认 true、受总开关门控）。
        /// 只在空组过滤本身生效时追加，不会单独把当前图藏起来。
        /// </summary>
        internal static bool IncludeCurrentEmptyMap =>
            EndlessWorld.Enabled && (RimExodusMod.Settings?.hideCurrentEmptyMapGroup ?? true);

        /// <summary>
        /// 单条空组口径：非玩家家园 + 当前没有玩家阵营 spawned pawn（+ 默认排除正在看的图）。
        /// 家园（含暂时无人的家）保留 = 原版"空家仍显示、当前图可点"语义；
        /// <paramref name="includeCurrentMap"/> = true 时把当前图也纳入（空邻图不冒空框）。
        /// 本体殖民者栏与 Colony Groups 兼容共用这一份判定。
        /// </summary>
        internal static bool ShouldHideEmpty(Map map, bool includeCurrentMap)
        {
            return map != null && !map.IsPlayerHome
                && (includeCurrentMap || map != Find.CurrentMap)
                && map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count == 0;
        }
    }
}
