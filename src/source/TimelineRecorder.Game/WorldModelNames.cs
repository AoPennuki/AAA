#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.IO;
using Brio.Resources.Extra;

namespace TimelineRecorder.Game;

internal static partial class WorldModelNames
{
    internal const string GrationName = "飞空战舰格拉提翁号";
    internal const string GrationModel = "bg/ex1/03_abr_a2/fld/a2f2/bgparts/a2f2_q2_hikut.mdl";
    internal const string GrationWithEffects = "bg/ex1/03_abr_a2/shared/for_bg/sgbg_a2f2_q2_airship2.sgb";
    internal const string CloudAirshipModel = "bg/ex1/03_abr_a2/fld/a2f1/bgparts/a2f1_i2_air01.mdl";
    internal const string CloudAirshipGroup = "bg/ex1/03_abr_a2/shared/for_bg/sgbg_a2f1_i2_air01.sgb";
    internal const string ArkAirshipLayer = "bg/ex1/05_zon_z2/rad/z2r3/level/bg.lgb";
    internal const uint ArkAirshipLayerId = 128051;
    internal const string ArkAirshipName = "影之国飞艇";
    internal const string ArkAirshipFullName = "影之国飞艇（完整）";
    internal const string ArkAirshipDeck = "bg/ex1/05_zon_z2/rad/z2r3/bgparts/z2r3_i2_body1.mdl";
    internal const string CloudAirshipMooring = "阿巴拉提亚云海飞艇（船体与停泊锚索）";
    private const string KuganeTower = "黄金港高塔";
    private const string IshgardCliffs = "伊修加德基础层山体";
    private const string GridaniaPavilion = "格里达尼亚旧街圆顶建筑";
    private const string KuganeTowerPath = "bg/ex2/02_est_e3/twn/e3t1/bgparts/e3t1_b0_tow2";
    private const string IshgardCliffsPath = "bg/ex1/01_roc_r2/twn/common/bgparts/r2t1_u0_ter";
    private const string GridaniaPavilionPath = "bg/ffxiv/fst_f1/twn/common/bgparts/f1t0_b0_shp";
    private const string GridaniaNewLayer = "bg/ffxiv/fst_f1/twn/f1t1/level/bg.lgb";
    private const string GridaniaParts = "bg/ffxiv/fst_f1/twn/common/bgparts/";
    private const string GridaniaCanopy = "魔女咖啡馆与栖木旅馆";
    private const string GridaniaCarpenters = "格里达尼亚刻木匠行会";
    private const string GridaniaQuiver = "格里达尼亚神勇队司令部";
    private const string UrqopachaModels = "bg/ex5/02_ykt_y6/fld/y6f1/bgparts/";
    private const string LavenderBedsModels = "bg/ffxiv/fst_f1/hou/f1h1/bgparts/";
    private const string Shisui = "bg/ex2/02_est_e3/dun/e3d1/";
    private const string ShisuiPassage = "紫水宫高廊栏杆与梁架";
    private const string CrystalTower = "水晶塔";
    private const string Lakeland = "bg/ex3/01_nvt_n4/fld/n4f1/";
    private const string Crystarium = "bg/ex3/01_nvt_n4/twn/n4t1/";
    private const string AmaurotDoomsdayPlanet = "亚马乌罗提灾厄地球";
    private const string AmaurotDoomsdayPlanetGroup = "bg/ex3/01_nvt_n4/shared/for_bg/sgbg_n4d6_a3_lsf10.sgb";

    internal sealed record AssemblyLayout(string Name, uint Anchor, float Radius, int Placements, uint[]? Members = null);
    internal sealed record AssemblyLayer(uint LayerId, int Placements, uint[]? Members = null, string[]? AssetPrefixes = null);
    internal sealed record AssemblyByLayers(string Name, uint Anchor, AssemblyLayer[] Layers, bool IsWholeMap = false);

    private const string AzysLla = "bg/ex1/03_abr_a2/fld/a2f2/level/bg.lgb";

    internal static AssemblyLayout[] VerifiedLayouts(string source, uint layerId) => (source, layerId) switch
    {
        (ArkAirshipLayer, ArkAirshipLayerId) => [new(ArkAirshipName, 0, 0, 141)],
        (AzysLla, 109344) => [new("魔大陆阿济兹拉中央塔", 5389046, 30, 80)],
        (AzysLla, 109610) => [new("阿济兹拉环壁浮岛", 5707965, 25, 131)],
        (AzysLla, 110170) => [new("阿济兹拉尖塔浮岛", 5698589, 1, 45)],
        (AzysLla, 109537) =>
        [
            new("阿济兹拉球形平台", 5437140, 1, 15),
            new("阿济兹拉球形设施（穹顶）", 5528424, 5, 26),
        ],
        (AzysLla, 111847) =>
        [
            new("阿济兹拉球顶尖塔（北组）", 5687892, 1, 8),
            new("阿济兹拉球顶尖塔（南组）", 5690068, 1, 8),
        ],
        ("bg/ex1/01_roc_r2/twn/r2t1/level/bg.lgb", 105060) =>
        [
            new(IshgardCliffs, 5010403, 0, 5, [5010403, 5010397, 5010398, 5010399, 5010400]),
        ],
        (GridaniaNewLayer, 78922) =>
        [
            new("格里达尼亚青貉门", 1070516, 0, 5, [1071106, 1070516, 1071107, 2625810, 2631417]),
            new("格里达尼亚白狼门", 1070517, 0, 4, [1070517, 2626453, 2631441, 2614520]),
            new("青貉门瞭望塔", 1070564, 0, 4, [1071335, 1070568, 1070564, 1071336]),
        ],
        ("bg/ffxiv/fst_f1/twn/f1t2/level/bg.lgb", 78959) =>
        [
            new("格里达尼亚黄蛇门", 1155223, 0, 7, [1155230, 1155223, 1155229, 1154557, 1154558, 2626386, 2631443]),
        ],
        _ => [],
    };

    internal static AssemblyByLayers[] VerifiedLayerAssemblies(string source) => source switch
    {
        GridaniaNewLayer =>
        [
            new(GridaniaCanopy, 1071607,
            [
                new(78901, 13, [1071607, 1411006, 1411009, 1411010, 1411011, 1411012, 1699189, 2622231,
                    2794326, 2794327, 1514628, 1514629, 3853064]),
                new(67729, 181),
            ]),
            new(GridaniaCarpenters, 1071583,
            [
                new(78914, 8, [1071583, 1070392, 1071357, 1071358, 1071359, 1071360, 1071361, 2114894]),
                new(67732, 282),
            ]),
            new(GridaniaQuiver, 2625858,
            [
                new(78908, 7, [2625858, 1070429, 1071353, 1071354, 1071355, 1071356, 2114897]),
                new(67731, 215),
            ]),
        ],
        "bg/ex5/02_ykt_y6/twn/y6t1/level/bg.lgb" =>
        [
            new("图莱尤拉桥梁（整座）", 9974566, [new(275336, 237)]),
            new("图莱尤拉室内摆设 A", 10238481, [new(279643, 93)]),
            new("图莱尤拉室内摆设 B", 10381679, [new(280692, 103)]),
            new("图莱尤拉室内摆设 C", 10398278, [new(280958, 113)]),
            new("图莱尤拉室内摆设 D", 10408962, [new(280961, 81)]),
            new("图莱尤拉室内摆设 E", 10415987, [new(281094, 93)]),
        ],
        "bg/ex3/01_nvt_n4/twn/n4t2/level/bg.lgb" =>
        [
            new("游末邦酒馆（含原摆设）", 7672180, [new(145709, 50)]),
            new("游末邦船只布置", 7403855, [new(144411, 5)]),
        ],
        Lakeland + "level/bg.lgb" =>
        [
            new($"{CrystalTower}（雷克兰德）", 7978885,
            [
                // BG_003 also contains unrelated vegetation. Keep the original tower meshes and their placements.
                new(242889, 12,
                [
                    7978885, 7978886, 7978887, 7978889, 7978890, 7978891, 7978892, 7978893, 7978894,
                    11194356, 11194379, 11194382,
                ]),
            ]),
        ],
        Crystarium + "level/bg.lgb" =>
        [
            new($"{CrystalTower}（水晶都）", 7550644, [new(197668, 17)]),
            .. ExpandedLayerAssemblies(source),
            new("水晶都市场摊位与摆设", 7681299, [new(183653, 249)]),
            new("水晶都酒馆墙体与摆设", 7684668, [new(191312, 194), new(237410, 56)]),
            new("水晶都房间 1（含原摆设）", 7858220, [new(242990, 70)]),
            new("水晶都房间 2（含原摆设）", 7855339, [new(242991, 77)]),
            new("水晶都房间 3（含原摆设）", 7857753, [new(242992, 61)]),
            new("水晶都房间 4（含原摆设）", 7858183, [new(242993, 56)]),
            new("水晶都房间 5（含原摆设）", 7858200, [new(242994, 94)]),
        ],
        "bg/ex1/03_abr_a2/evt/a2e4/level/bg.lgb" =>
        [
            new("利奥法德的房间（含原摆设）", 6075021, [new(119685, 463), new(119831, 22), new(123073, 5)]),
        ],
        "bg/ex2/02_est_e3/evt/e3e1/level/bg.lgb" =>
        [
            new("乌尔达哈商会馆接待室摆设", 6619061, [new(128809, 99)]),
        ],
        "bg/ex3/01_nvt_n4/evt/n4e8/level/bg.lgb" =>
        [
            new("机械遗迹坑道阿诺古的房间摆设", 8362889, [new(254187, 209), new(254488, 1)]),
        ],
        "bg/ex4/03_kld_k5/evt/k5e1/level/bg.lgb" =>
        [
            new("正厅原版房间摆设", 8508741, [new(257137, 141)]),
        ],
        "bg/ex4/02_mid_m5/twn/m5t1/level/bg.lgb" =>
        [
            new("拉札罕酒馆墙体与摆设", 8612611, [new(257961, 169)]),
            new("拉札罕城门与台阶", 8759635, [new(260078, 85)]),
        ],
        "bg/ffxiv/sea_s1/pvp/s1p1/level/bg.lgb" =>
        [
            new("狼狱停船场船只外部摆设", 4213944, [new(91561, 259)]),
        ],
        "bg/ffxiv/sea_s1/fld/s1f3/level/bg.lgb" =>
        [
            new("东拉诺西亚酒馆摆设", 3645602, [new(81879, 184)]),
            new("东拉诺西亚酒馆附室摆设", 3870556, [new(83947, 145)]),
        ],
        "bg/ex1/02_dra_d2/twn/d2t1/level/bg.lgb" =>
        [
            new("田园郡店铺 D 摆设", 11576237, [new(291696, 158)]),
        ],
        "bg/ex1/03_abr_a2/fld/a2f1/level/bg.lgb" =>
        [
            // The map layer also contains terrain rock 5759946. Copy only the ship, anchors and ropes.
            new(CloudAirshipMooring, 5764412,
                [new(104639, 7, [5764406, 5764407, 5764408, 5764412, 5764413, 5764414, 5890418])]),
        ],
        "bg/ex5/03_ocn_o6/evt/o6e1/level/bg.lgb" =>
        [
            new("幻境村船只与周围礁石", 11594399, [new(291758, 9)]),
            new("幻境村原版长椅布置", 11383901, [new(291892, 20)]),
        ],
        "bg/ffxiv/sea_s1/fld/s1f2/level/bg.lgb" =>
        [
            new("拉诺西亚低地造船厂室内", 2637401, [new(79078, 150)]),
            new("拉诺西亚低地小船坞与摆设", 2379292, [new(78084, 45), new(78998, 161)]),
            new("拉诺西亚低地巨岩原版布置", 3900209, [new(91960, 58)]),
        ],
        "bg/ex4/05_zon_z5/evt/z5e4/level/bg.lgb" =>
        [
            new("零的领域远景浮岛与建筑", 9315877, [new(267820, 91)]),
        ],
        "bg/ex1/02_dra_d2/fld/d2f1/level/bg.lgb" =>
        [
            new("龙堡参天高地山岩与坡道图层", 5166150, [new(107308, 80)]),
        ],
        "bg/ffxiv/fst_f1/bah/f1b1/level/bg.lgb" =>
        [
            new("陨石背阴地岩群与台阶图层", 4517216, [new(96992, 132)]),
        ],
        "bg/ffxiv/fst_f1/evt/f1ea/level/bg.lgb" =>
        [
            new("魔人的藏身之处房屋与摆设", 9307300, [new(269660, 181)]),
            new("魔人的藏身之处入口与摆设", 9342546, [new(269717, 125)]),
        ],
        "bg/ffxiv/roc_r1/fld/r1fb/level/bg.lgb" =>
        [
            new("狮鹫大桥原版桥身与摆设", 4577001, [new(97687, 361)]),
        ],
        "bg/ffxiv/wil_w1/fld/w1f4/level/bg.lgb" =>
        [
            new("南萨纳兰桥梁与桥畔摆设", 3838149, [new(66358, 118)]),
        ],
        "bg/ffxiv/wil_w1/fld/w1fc/level/bg.lgb" =>
        [
            new("陆行鸟广场桥梁与桥畔摆设", 4927620, [new(103996, 115)]),
        ],
        "bg/ex4/02_mid_m5/btl/m5b1/level/bg.lgb" =>
        [
            new("伟大冰原飞空艇基地", 8866458, [new(260617, 415), new(262803, 49), new(263872, 3)]),
            new("伟大冰原飞空艇基地围栏", 8874775, [new(262803, 49)]),
        ],
        "bg/ex5/08_vsl_v6/evt/v6e1/level/bg.lgb" =>
        [
            new("无名浮岛飞空艇布置（v6e1）", 12290305, [new(300703, 3)]),
        ],
        "bg/ex5/08_vsl_v6/evt/v6e2/level/bg.lgb" =>
        [
            new("无名浮岛飞空艇布置（v6e2）", 12531255, [new(301131, 3)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1d5/level/bg.lgb" =>
        [
            new("无限城市街古迹门楼（f1d5）", 4627588, [new(98429, 19)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1d8/level/bg.lgb" =>
        [
            new("无限城市街古迹门楼（f1d8）", 6156876, [new(120849, 18)]),
            new("无限城市街古迹岩群（f1d8）", 6158582, [new(120856, 6)]),
        ],
        "bg/ex5/01_xkt_x6/dun/x6d3/level/bg.lgb" =>
        [
            new("亚历山德里亚城堡图层（阶段 1）", 10416619, [new(281113, 131)]),
            new("亚历山德里亚城堡图层（阶段 2）", 10445922, [new(281675, 8)]),
            new("亚历山德里亚城堡图层（阶段 3）", 10446111, [new(281676, 56)]),
        ],
        "bg/ffxiv/sea_s1/fld/s1f1/level/bg.lgb" =>
        [
            new("中拉诺西亚利姆萨城门", 3683311, [new(77570, 38)]),
        ],
        "bg/ffxiv/sea_s1/hou/s1h1/level/bg.lgb" =>
        [
            new("海雾村城门与塔楼", 3962145, [new(84980, 8)]),
            new("海雾村城门与塔楼（复制图层）", 5328174, [new(108896, 8)]),
        ],
        "bg/ffxiv/fst_f1/twn/f1t2/level/bg.lgb" =>
        [
            new("格里达尼亚旧街围墙布置", 2650017, [new(79160, 26)]),
        ],
        "bg/ffxiv/fst_f1/fld/f1f3/level/bg.lgb" =>
        [
            new("黑衣森林南部林区岩群", 1824697, [new(252741, 63)]),
        ],
        "bg/ffxiv/fst_f1/fld/f1f4/level/bg.lgb" =>
        [
            new("黑衣森林北部林区岩群", 3661205, [new(253085, 106)]),
        ],
        "bg/ex5/01_xkt_x6/fld/x6f3/level/bg.lgb" =>
        [
            new("活着的记忆阶段 2 岩群", 10413506, [new(274448, 16)]),
        ],
        "bg/ex5/02_ykt_y6/dun/y6d2/level/bg.lgb" =>
        [
            new("沃刻佐莫山第三阶段崖壁", 10164759, [new(280965, 47)]),
        ],
        "bg/ex3/01_nvt_n4/fld/n4f5/level/bg.lgb" =>
        [
            new("拉凯提卡大森林岩石布置", 8269888, [new(252170, 2)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1de/level/bg.lgb" =>
        [
            new("废弃墓地门洞布置", 12475091, [new(303441, 17)]),
            new("废弃墓地石柱 B", 12385622, [new(302240, 7)]),
            new("废弃墓地石柱 C", 12385855, [new(302249, 12)]),
            new("废弃墓地石柱 U", 12390640, [new(302285, 30)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1dc/level/bg.lgb" =>
        [
            new("废屋地下室石柱布置", 10486230, [new(281874, 15)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1d2/level/bg.lgb" =>
        [
            new("静语庄园地下室石柱（f1d2）", 3905951, [new(84431, 15)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1d4/level/bg.lgb" =>
        [
            new("静语庄园地下室石柱（f1d4）", 4487068, [new(96483, 15)]),
            new("静语庄园二楼主房门", 4484553, [new(96823, 2)]),
        ],
        "bg/ffxiv/fst_f1/dun/f1d9/level/bg.lgb" =>
        [
            new("亡灵府邸闹鬼庄园地下室石柱", 6337746, [new(124685, 15)]),
        ],
        "bg/ffxiv/fst_f1/evt/f1ec/level/bg.lgb" =>
        [
            new("星芒市场围栏布置", 11006359, [new(288743, 167)]),
        ],
        "bg/ffxiv/wil_w1/dun/w1d5/level/bg.lgb" =>
        [
            new("天幕魔导城墙板布置", 9273095, [new(267197, 22)]),
        ],
        "bg/ffxiv/wil_w1/hou/w1h1/level/bg.lgb" =>
        [
            new("高脚孤丘围墙（原图层）", 4321426, [new(93763, 4), new(93764, 2), new(93766, 2)]),
            new("高脚孤丘围墙（复制图层）", 5288456, [new(108340, 4), new(108341, 2), new(108342, 2)]),
        ],
        "bg/ex4/03_kld_k5/twn/k5t1/level/bg.lgb" =>
        [
            new("旧萨雷安成排座椅 1", 8903108, [new(261083, 99)]),
            new("旧萨雷安成排座椅 2", 8836062, [new(261084, 99)]),
        ],
        "bg/ex5/02_ykt_y6/evt/y6e1/level/bg.lgb" =>
        [
            new("金凰大堂后侧立柱 02", 10061637, [new(276119, 231)]),
            new("金凰大堂后侧立柱 04", 10062116, [new(276123, 231)]),
        ],
        "bg/ex5/01_xkt_x6/evt/x6eb/level/bg.lgb" =>
        [
            new("仓库栋10-29黑色墙板", 11825816, [new(294484, 21)]),
        ],
        Shisui + "level/bg.lgb" =>
        [
            new(ShisuiPassage, 12480692,
            [
                new(127026, 64,
                [
                    6731439, 6731444, 6731445, 6731446, 6731447, 6731448, 12480692, 12480743, 12480744,
                    12480889, 12480890, 12480891, 12480893, 12480894, 12480895, 12480896, 12480897, 12480899,
                    12480905, 12480907, 12480908, 12480909, 12480910, 12480916, 12480919, 12481020, 12481022, 12481023,
                    12481025, 12481026, 12481027, 12481029, 12481030, 12481034, 12481047, 12481048, 12481049, 12481050,
                    12481051, 12481052, 12481053, 12481054, 12481055, 12481056, 12481059, 12481060, 12481063, 12481065,
                    12481066, 12481067, 12481069, 12481072, 12481074, 12481075, 12481078, 12481079, 12481080, 12481081,
                    12481084, 12481085, 12481086, 12481087, 12481088, 12481093,
                ]),
            ]),
        ],
        _ => ExpandedLayerAssemblies(source),
    };

    internal static string? PlacementName(string map, uint anchor) => (map, anchor) switch
    {
        ("e3t1", 6431642) => KuganeTower,
        ("f1t2", 1154169) => GridaniaPavilion,
        ("c1w4", 12640973) => "奥克塞西亚行星环形远景地表",
        ("d2fa", 5840981) => "武神斗技场环形看台",
        ("f1f2", 8312754) => "黑衣森林东部林区崖壁地形",
        ("r2e5", 5698706) => "轻羽斗场弧形墙体",
        ("r2t2", 5497315) => "伊修加德砥柱层弧形平台与墙体",
        ("r2t2", 5504209) => "伊修加德砥柱层背景建筑布置",
        ("w1t2", 4977802) => "乌尔达哈来生回廊远景建筑",
        _ => null,
    };

    internal static string? MixedPlacementName(string map, string layer, string sharedGroup) => (map, layer) switch
    {
        ("y6f1", "a1_twn01" or "a1_twn02" or "a2_twn03" or "b1_twn01" or "b2_twn01")
            when Path.GetFileName(sharedGroup).StartsWith("sgbg_y6f1_", StringComparison.Ordinal) => $"奥阔帕恰山房屋（{layer}）",
        ("n4t2", "n4t2_sakaba01") when sharedGroup.EndsWith("/sgbg_n4t2_a0_pub01.sgb", StringComparison.Ordinal) => "游末邦酒馆主体",
        ("y6t1", "y6t1_bridge01") when sharedGroup.EndsWith("/sgbg_y6t1_g0_brg01.sgb", StringComparison.Ordinal) => "图莱尤拉桥梁入口段",
        ("f1h1", _) when Path.GetFileNameWithoutExtension(sharedGroup) is
            "sgbg_f1h1_a1_lamp1" or "sgbg_f1h1_a1_lamp2" or "sgbg_f1h1_a1_lamp3" => $"薰衣草苗圃路灯（{Path.GetFileNameWithoutExtension(sharedGroup)[^1]} 型）",
        _ => null,
    };

    internal static string SharedGroupName(string path, IEnumerable<string>? models = null)
    {
        string original = Path.GetFileNameWithoutExtension(path);
        return path switch
        {
            GrationWithEffects => $"{GrationName}（原版地图组）",
            "bg/ex1/03_abr_a2/shared/for_bg/sgbg_a2f2_q2_airship1.sgb" => $"{GrationName}（船体与特效子组）",
            CloudAirshipGroup => "阿巴拉提亚云海飞艇（原版船体）",
            DalriadaExterior => "旗舰达尔里阿达号（原版舰体）",
            "bgcommon/world/emp/shared/for_bg/sgbg_w_emp_018_05b.sgb" => "旗舰达尔里阿达号（轰炸演出组）",
            "bgcommon/world/emp/shared/for_bg/sgbg_w_emp_018_05c.sgb" => "旗舰达尔里阿达号（轰炸演出舰体）",
            AmaurotDoomsdayPlanetGroup => AmaurotDoomsdayPlanet,
            "bg/ffxiv/fst_f1/shared/for_bg/sgbg_f1t0_a0_door2.sgb" => "格里达尼亚白狼门门扇",
            _ => $"{ClassifySharedGroup(path) ?? SharedModelCategory(models) ?? "原版场景组"}（{original}）",
        };
    }

    private static string? SharedModelCategory(IEnumerable<string>? models)
    {
        if (models == null) return null;
        string? category = null;
        foreach (string model in models)
        {
            string? type = Classify(PathIndex.ParsePath(model));
            if (type == null || category != null && category != type) return null;
            category = type;
        }
        return category;
    }

    internal sealed record VerifiedName(string Name, string SearchTerms, string Map, string Source);

    private static readonly VerifiedName KuganeTowerPart = new(KuganeTower, "建筑 塔楼 高塔 Kugane tower", "黄金港", "bg.lgb · GUD_b0");
    private static readonly VerifiedName IshgardCliffPart = new(IshgardCliffs, "悬崖 山体 地形 Ishgard cliffs", "伊修加德基础层", "bg.lgb · r2t0_u0_all");
    private static readonly VerifiedName GridaniaPavilionPart = new(GridaniaPavilion, "房屋 建筑 圆顶 pavilion", "格里达尼亚旧街", "bg.lgb · f1t0_e1_airtifact");
    private static readonly VerifiedName UrqopachaShell = new("奥阔帕恰山房屋外壳", "房屋 住宅 建筑 Urqopacha",
        "奥阔帕恰山", "bg.lgb · a1_twn01 / a1_twn02 / a2_twn03 / b1_twn01 / b2_twn01");
    private static readonly VerifiedName LavenderBedsLamp = new("薰衣草苗圃路灯", "灯 路灯 照明 Lavender Beds lamp",
        "薰衣草苗圃", "bg.lgb · f1h1_a_lamp");

    private static readonly FrozenDictionary<string, VerifiedName> Verified = new Dictionary<string, VerifiedName>
    {
        [GrationModel] = new(GrationName, "飞艇 飞空艇 战舰 Gration Airship",
            "魔大陆阿济兹拉", "bg.lgb · a2f2_q1_1 · sgbg_a2f2_q2_airship2"),
        [CloudAirshipModel] = new("阿巴拉提亚云海飞艇", "飞艇 飞空艇 锚索 停泊 Airship",
            "阿巴拉提亚云海", "bg.lgb · a2f1_i2_airship"),
        [ArkAirshipDeck] = new("影之国飞艇长甲板", "飞艇 飞空艇 长甲板 影之国 Dun Scaith Lady Radlia Airship",
            "影之国", "bg.lgb · z2r3_bos01"),
        [GridaniaParts + "f1t0_b0_caf00.mdl"] = new(GridaniaCanopy, "咖啡馆 旅馆 酒馆 冒险者行会 Canopy",
            "格里达尼亚新街", "bg.lgb · f1t0_a1_airtifact · f1t0_ia1_group"),
        [GridaniaParts + "f1t0_b0_caf00i.mdl"] = new(GridaniaCanopy, "咖啡馆 旅馆 酒馆 冒险者行会 Canopy",
            "格里达尼亚新街", "bg.lgb · f1t0_a1_airtifact · f1t0_ia1_group"),
        [GridaniaParts + "f1t0_b0_mok00.mdl"] = new(GridaniaCarpenters, "木工 刻木匠 行会 Carpenters",
            "格里达尼亚新街", "bg.lgb · f1t0_f1_airtifact · f1t0_if1_group"),
        [GridaniaParts + "f1t0_b0_kik00.mdl"] = new(GridaniaQuiver, "神勇队 司令部 弓箭手行会 建筑 Quiver",
            "格里达尼亚新街", "bg.lgb · f1t0_e2_airtifact · f1t0_ie2_group"),
        [UrqopachaModels + "y6f1_a1_stc0b.mdl"] = UrqopachaShell,
        [UrqopachaModels + "y6f1_a1_stc0c.mdl"] = UrqopachaShell,
        [UrqopachaModels + "y6f1_b0_stc1a.mdl"] = UrqopachaShell,
        [UrqopachaModels + "y6f1_b0_stc1d.mdl"] = UrqopachaShell,
        [LavenderBedsModels + "f1h1_a1_lamp1.mdl"] = LavenderBedsLamp,
        [LavenderBedsModels + "f1h1_a1_lamp2.mdl"] = LavenderBedsLamp,
        [LavenderBedsModels + "f1h1_a1_lamp3.mdl"] = LavenderBedsLamp,
        ["bg/ex3/01_nvt_n4/twn/n4t2/bgparts/n4t2_a0_pub01.mdl"] = new("游末邦酒馆外壳", "酒馆 建筑 Eulmore pub",
            "游末邦", "bg.lgb · n4t2_sakaba01"),
        ["bg/ex5/02_ykt_y6/twn/y6t1/bgparts/y6t1_g0_brg01.mdl"] = new("图莱尤拉桥身", "桥 桥梁 Tuliyollal bridge",
            "图莱尤拉", "bg.lgb · y6t1_bridge01"),
        [Shisui + "bgparts/e3d1_a0_arf12.mdl"] = new("紫水宫短栏杆", "栏杆 围栏 高廊 廊桥 rail", "紫水宫", "bg.lgb · SE_e3d1_phs03"),
        [Shisui + "bgparts/e3d1_a0_arf13.mdl"] = new("紫水宫异形栏杆", "栏杆 围栏 高廊 廊桥 rail", "紫水宫", "bg.lgb · SE_e3d1_phs03"),
        [Shisui + "bgparts/e3d1_a0_stc47.mdl"] = new("紫水宫高廊梁架", "横梁 梁架 高廊 廊桥 beam", "紫水宫", "bg.lgb · SE_e3d1_phs03"),
        [Shisui + "bgparts/e3d1_a0_stc48.mdl"] = new("紫水宫高廊梁架", "横梁 梁架 高廊 廊桥 beam", "紫水宫", "bg.lgb · SE_e3d1_phs03"),
        ["bgcommon/nature/earth/bgparts/earth01.mdl"] = new("亚伊太利斯（从月面所见的行星）",
            "地球 星球 行星 地表 Earth Etheirys", "叹息海", "earth01.sgb · earth01a.mtrl"),
        ["bg/ex3/01_nvt_n4/dun/n4d6/bgparts/n4d6_a3_all01.mdl"] = new(AmaurotDoomsdayPlanet,
            "灾厄 末日 地球 星球 行星 Amaurot planet", "亚马乌罗提", "bg.lgb · dst03 · sgbg_n4d6_a3_lsf10.sgb"),
        ["bg/ffxiv/lak_l1/fld/l1f1/bgparts/l1f1_u1_cryt1.mdl"] = new(CrystalTower,
            "古代亚拉戈 希尔科斯塔 Crystal Tower Syrcus", "摩杜纳", "bg.lgb · bgparts_u1_crystaltower"),
        ["bg/ffxiv/lak_l1/fld/l1f1/bgparts/l1f1_r3_hashi.mdl"] = new("八剑士前庭石桥",
            "摩杜纳 水晶塔 八剑士 前庭 Crystal Tower", "摩杜纳", "bg.lgb · bgparts_crysdun"),
        ["bg/ffxiv/lak_l1/fld/l1f1/bgparts/l1f1_u3_hiku1.mdl"] = new($"{Agrius}（银泪湖残骸）",
            "阿格里俄斯号 密约之塔 尘世幻龙 摩杜纳 飞空战舰 Agrius", "摩杜纳", "bg.lgb · bgparts_u3_hiku"),
        [KeeperOfTheLake + "bgparts/l1d1_q1_tow01.mdl"] = new($"{Agrius}（密约之塔舰体）",
            "阿格里俄斯号 密约之塔 尘世幻龙 飞空战舰 Agrius Keeper of the Lake",
            "幻龙残骸密约之塔", "bg.lgb · l1d1_tower"),
        ["bgcommon/world/emp/018/bgparts/w_emp_018_02a.mdl"] = new("加雷马飞空战舰（船体部件）",
            "达尔里阿达 博兹雅 扎杜诺尔 帝国旗舰 飞空战舰 Dalriada", "加雷马共享资源",
            "扎杜诺尔高原 · bg.lgb · path_anim · sgbg_w_emp_018_05a"),
        [Lakeland + "bgparts/n4f1_c1_towr1.mdl"] = new(CrystalTower,
            "希尔科斯塔 Crystal Tower Syrcus", "雷克兰德", "bg.lgb · BG_003"),
        [Crystarium + "bgparts/n4t1_c1_towr1.mdl"] = new(CrystalTower,
            "希尔科斯塔 Crystal Tower Syrcus", "水晶都", "bg.lgb · n4t1_ct_crystal_tower"),
        ["bg/ex1/03_abr_a2/fld/a2f2/bgparts/a2f2_b2_und01.mdl"] = new("阿济兹拉旗舰岛舰腹",
            "魔大陆 旗舰岛 中央舰体 中央战舰 Flagship", "魔大陆阿济兹拉", "bg.lgb · a2f2_b2_under"),
        ["bg/ffxiv/fst_f1/dun/f1da/bgparts/f1da_a0_stc19.mdl"] = new("巴埃萨长城墙体",
            "巴埃萨 长城 城墙 Baelsar's Wall", "巴埃萨长城", "bg.lgb · ML_f1da_phs3_1"),
        ["bg/ex6/01_vsl_v7/fld/v7f1/bgparts/v7f1_t1_wal01.mdl"] = new("v7f1 飞船体地形",
            "ex6 整图 舰体 飞船 v7f1", "v7f1", "bg.lgb · v7f1_t1_tikei"),
        ["bg/ex1/05_zon_z2/rad/z2r3/bgparts/z2r3_a0_moon1.mdl"] = new("影之国巨月",
            "月球 月亮 月盘 天体 Moon", "影之国", "bg.lgb · z2r3_dst00 · z2r3_a0_moon1a.mtrl"),
        ["bg/ex2/02_est_e3/fld/e3ff/bgparts/e3ff_a1_moon1.mdl"] = new("黄金大桥月盘",
            "月球 月亮 月盘 天体 Moon", "黄金大桥", "bg.lgb · phs01_6 · e3ff_a0_moon1a.mtrl"),
        ["bg/ex5/01_xkt_x6/fld/x6f1/bgparts/x6f1_b0_sun01.mdl"] = new("遮阳棚（带支架）",
            "遮阳布 雨棚", "夏劳尼荒野", "bg.lgb · x6f1_div09"),
        ["bg/ex5/01_xkt_x6/fld/x6f1/bgparts/x6f1_b0_sun02.mdl"] = new("遮阳布",
            "遮阳棚 雨棚", "夏劳尼荒野", "bg.lgb · x6f1_div09"),
        ["bg/ex4/04_uvs_u5/fld/u5f1/bgparts/u5f1_b2_dor2b.mdl"] = new("拱形门板",
            "门 门板", "叹息海", "sgbg_u5f1_b3_plnt4a.sgb"),
        ["bg/ex5/06_nvt_n6/cnt/n6c3/bgparts/n6c3_xx_sun03.mdl"] = new("环境光束",
            "光柱 光线", "朝圣交错路", "bg.lgb · n6c3_lsf · _n_lightshaft_s0_000.tex"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> ClassifiedTypes = new Dictionary<string, string>
    {
        ["Airship"] = "飞艇", ["Banner"] = "旗帜", ["Base"] = "基座", ["Bed"] = "床",
        ["Boss"] = "首领", ["Box"] = "箱子", ["Bridge"] = "桥", ["Building"] = "建筑",
        ["Cabinet"] = "柜子", ["Ceiling"] = "天花板", ["Chair"] = "椅子", ["Coins"] = "钱币",
        ["Crystal"] = "水晶", ["Decoration"] = "装饰", ["Desk"] = "书桌", ["Door"] = "门",
        ["Fence"] = "围栏", ["Fish"] = "鱼", ["Floor"] = "地板", ["Flower"] = "花",
        ["Foliage"] = "植被", ["Furniture"] = "家具", ["Gate"] = "大门", ["Glass"] = "玻璃",
        ["Grass"] = "草", ["Item"] = "物品", ["Ivy"] = "藤蔓", ["Lamp"] = "灯",
        ["Landscape"] = "景观", ["Light"] = "灯", ["Nature"] = "自然景物", ["Pillar"] = "柱子",
        ["Pipe"] = "管道", ["Pole"] = "杆子", ["Pot"] = "罐子", ["Railing"] = "栏杆",
        ["Rock"] = "岩石", ["Roof"] = "屋顶", ["Room"] = "房间", ["Rubble"] = "碎石",
        ["Rug"] = "地毯", ["Sea"] = "海面", ["Shelf"] = "架子", ["Sign"] = "标牌",
        ["Sofa"] = "沙发", ["Stairs"] = "楼梯", ["Stall"] = "摊位", ["Steps"] = "台阶",
        ["Stone"] = "石块", ["Structure"] = "结构件", ["Table"] = "桌子", ["Terrain"] = "地形",
        ["Tower"] = "塔", ["Tree"] = "树", ["Wall"] = "墙体", ["Water"] = "水面",
        ["Weapon"] = "武器", ["Window"] = "窗户",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Exact tokens from background resource names. Ambiguous abbreviations such as
    // sun, star, gar, or obj need an exact asset or map reference.
    private static readonly FrozenDictionary<string, string> FileTypes = new Dictionary<string, string>
    {
        ["house"] = "房屋", ["hou"] = "房屋", ["hous"] = "房屋",
        ["building"] = "建筑", ["bld"] = "建筑", ["buil"] = "建筑", ["bild"] = "建筑",
        ["castle"] = "城堡", ["tent"] = "帐篷", ["tnt"] = "帐篷", ["wall"] = "墙体", ["kabe"] = "墙体",
        ["tower"] = "塔", ["twr"] = "塔", ["towe"] = "塔", ["roof"] = "屋顶", ["rff"] = "屋顶",
        ["ceiling"] = "天花板", ["ceil"] = "天花板", ["floor"] = "地板", ["yuka"] = "地板", ["yuk"] = "地板",
        ["platform"] = "平台", ["scaffold"] = "脚手架", ["stair"] = "楼梯", ["stairs"] = "楼梯",
        ["kaid"] = "楼梯", ["kaidan"] = "楼梯", ["ladder"] = "梯子", ["ldr"] = "梯子",
        ["slope"] = "斜坡", ["slp"] = "斜坡", ["doorway"] = "门洞", ["gatdr"] = "门部件",
        ["drgro"] = "门部件", ["window"] = "窗户", ["wnd"] = "窗户", ["mado"] = "窗户",
        ["lamp"] = "灯", ["light"] = "灯", ["ligh"] = "灯", ["lght"] = "灯", ["lantern"] = "灯笼",
        ["lightshaft"] = "光柱", ["torch"] = "火把", ["candle"] = "蜡烛",
        ["stone"] = "石块", ["ston"] = "石块", ["stns"] = "石块", ["rock"] = "岩石", ["iwa"] = "岩石",
        ["boulder"] = "巨石", ["rubble"] = "瓦砾", ["gareki"] = "瓦砾", ["gare"] = "瓦砾",
        ["debr"] = "碎片", ["debris"] = "碎片", ["brick"] = "砖块", ["brk"] = "砖块",
        ["beam"] = "横梁", ["gird"] = "横梁", ["girder"] = "横梁", ["arch"] = "拱形结构", ["arc"] = "拱形结构",
        ["frame"] = "框架", ["frm"] = "框架", ["rail"] = "栏杆", ["railing"] = "栏杆", ["fence"] = "围栏",
        ["grate"] = "格栅", ["lattice"] = "格栅", ["grille"] = "格栅", ["grl"] = "格栅",
        ["wood"] = "木料", ["plank"] = "木板", ["board"] = "板材", ["bord"] = "板材", ["log"] = "原木",
        ["panel"] = "面板", ["pnl"] = "面板", ["ita"] = "板件",
        ["net"] = "网", ["rope"] = "绳索", ["rop"] = "绳索", ["wire"] = "线缆", ["chain"] = "链条", ["chn"] = "链条",
        ["pillar"] = "立柱", ["pilr"] = "立柱", ["pila"] = "立柱", ["column"] = "立柱", ["colm"] = "立柱",
        ["vase"] = "花瓶", ["jar"] = "罐子", ["barrel"] = "桶", ["barr"] = "桶", ["bucket"] = "水桶",
        ["basket"] = "篮子", ["crate"] = "板条箱", ["chest"] = "箱柜", ["bench"] = "长凳",
        ["table"] = "桌子", ["tabl"] = "桌子", ["tana"] = "架子", ["book"] = "书", ["bok"] = "书",
        ["bookshelf"] = "书架", ["bag"] = "袋子", ["sack"] = "麻袋", ["cup"] = "杯子", ["mug"] = "杯子",
        ["bottle"] = "瓶子", ["flask"] = "瓶子", ["teapot"] = "茶壶", ["kettle"] = "壶", ["tray"] = "托盘",
        ["dish"] = "盘子", ["plate"] = "板件", ["mirror"] = "镜子", ["clock"] = "钟",
        ["curtain"] = "窗帘", ["curt"] = "窗帘", ["flag"] = "旗帜", ["flg"] = "旗帜",
        ["statue"] = "雕像", ["sekizo"] = "石像", ["zou"] = "雕像", ["monument"] = "纪念碑", ["signboard"] = "招牌",
        ["picture"] = "画框", ["painting"] = "画作", ["pic"] = "画作", ["poster"] = "海报",
        ["road"] = "道路", ["roa"] = "道路", ["pavement"] = "铺地", ["trail"] = "小径",
        ["tunnel"] = "隧道", ["tun"] = "隧道", ["cave"] = "洞穴", ["cliff"] = "崖壁", ["clf"] = "崖壁",
        ["pier"] = "栈桥", ["deck"] = "甲板", ["dock"] = "码头", ["bridge"] = "桥", ["brid"] = "桥", ["hasi"] = "桥",
        ["ship"] = "船", ["boat"] = "小船", ["raft"] = "筏", ["airship"] = "飞艇", ["sail"] = "帆", ["wing"] = "翼",
        ["cart"] = "推车", ["wagon"] = "货车", ["wheel"] = "轮子", ["gear"] = "齿轮", ["cog"] = "齿轮",
        ["crane"] = "起重机", ["winch"] = "绞盘", ["lift"] = "升降台", ["elevator"] = "升降台", ["elev"] = "升降台",
        ["pipe"] = "管道", ["drain"] = "排水口", ["valve"] = "阀门", ["vent"] = "通风口",
        ["fan"] = "风扇", ["rotor"] = "转子", ["shaft"] = "轴", ["shaf"] = "轴",
        ["tank"] = "储罐", ["container"] = "容器", ["cont"] = "容器",
        ["carpet"] = "地毯", ["carp"] = "地毯", ["tile"] = "地砖", ["til"] = "地砖",
        ["sand"] = "沙地", ["snow"] = "雪", ["ice"] = "冰", ["frost"] = "霜",
        ["flower"] = "花", ["flow"] = "花", ["bush"] = "灌木", ["shrub"] = "灌木", ["bsh"] = "灌木",
        ["leaf"] = "叶片", ["plnt"] = "植物", ["plant"] = "植物", ["twig"] = "枝条",
        ["root"] = "树根", ["trunk"] = "树干", ["stump"] = "树桩", ["bamboo"] = "竹子", ["palm"] = "棕榈",
        ["mush"] = "蘑菇", ["mushroom"] = "蘑菇", ["vine"] = "藤蔓", ["reed"] = "芦苇",
        ["fog"] = "雾", ["smoke"] = "烟", ["steam"] = "蒸汽", ["mist"] = "薄雾",
        ["waterfall"] = "瀑布", ["lake"] = "湖面", ["water"] = "水面", ["river"] = "河面", ["ocean"] = "海面", ["wave"] = "波浪",
        ["terrain"] = "地形", ["tera"] = "地形", ["land"] = "地面", ["island"] = "岛屿", ["islet"] = "小岛",
        ["mountain"] = "山体", ["yama"] = "山体", ["yam"] = "山体", ["ravine"] = "山谷",
        ["ground"] = "地面", ["grnd"] = "地面", ["cobble"] = "铺石", ["grass"] = "草",
        ["tooth"] = "齿", ["toge"] = "尖刺", ["bark"] = "树皮", ["logpile"] = "木柴堆",
        ["fish"] = "鱼", ["bird"] = "鸟", ["bone"] = "骨骼", ["skull"] = "头骨", ["egg"] = "蛋",
        ["balloon"] = "气球", ["canopy"] = "顶棚", ["awning"] = "遮阳棚", ["parasol"] = "阳伞", ["umbrella"] = "伞",
        ["armor"] = "装甲", ["armr"] = "装甲", ["helmet"] = "头盔", ["mask"] = "面具", ["trap"] = "机关",
        ["portal"] = "传送门", ["warp"] = "传送装置", ["crst"] = "水晶", ["ore"] = "矿石", ["geode"] = "晶洞",
        ["sky"] = "天空模型", ["cloud"] = "云", ["moon"] = "月亮模型", ["planet"] = "行星模型",
        ["galaxy"] = "星系模型", ["meteor"] = "流星模型", ["meteorite"] = "陨石", ["constellation"] = "星座模型",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static VerifiedName? FindVerified(string path)
    {
        if (Verified.GetValueOrDefault(path) is { } name) return name;
        if (path.Length == KuganeTowerPath.Length + 5 && path.StartsWith(KuganeTowerPath, StringComparison.OrdinalIgnoreCase) &&
            path[KuganeTowerPath.Length] is >= 'a' and <= 'h' && path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            return KuganeTowerPart;
        if (path.Length == IshgardCliffsPath.Length + 6 && path.StartsWith(IshgardCliffsPath, StringComparison.OrdinalIgnoreCase) &&
            path[IshgardCliffsPath.Length] is >= '0' and <= '4' && path.EndsWith("a.mdl", StringComparison.OrdinalIgnoreCase))
            return IshgardCliffPart;
        if (path.StartsWith(GridaniaPavilionPath, StringComparison.OrdinalIgnoreCase) &&
            path.AsSpan(GridaniaPavilionPath.Length) is "00.mdl" or "01.mdl" or "03.mdl" or "1b.mdl" or "1c.mdl" or "1d.mdl")
            return GridaniaPavilionPart;
        return null;
    }

    internal static string? Classify(GamePathInfo info) =>
        ClassifyFileName(info.Path) ?? ClassifiedTypes.GetValueOrDefault(info.AssetType.Trim());

    private static readonly FrozenDictionary<string, string> LayoutTypes = new Dictionary<string, string>
    {
        ["air"] = "飞艇", ["bui"] = "建筑", ["bld"] = "建筑", ["building"] = "建筑",
        ["plnt"] = "植物", ["plant"] = "植物", ["tree"] = "树木", ["tre"] = "树木",
        ["flower"] = "花卉", ["grass"] = "草地", ["rock"] = "岩石", ["rck"] = "岩石",
        ["gareki"] = "瓦砾", ["wall"] = "墙体", ["kabe"] = "墙体", ["door"] = "门", ["gate"] = "大门",
        ["bridge"] = "桥", ["road"] = "道路", ["roa"] = "道路", ["ground"] = "地面", ["grnd"] = "地面",
        ["terrain"] = "地形", ["tera"] = "地形", ["mtn"] = "山体", ["yama"] = "山体",
        ["sea"] = "海面", ["water"] = "水景", ["wat"] = "水景", ["cave"] = "洞穴",
        ["fence"] = "围栏", ["tower"] = "塔", ["roof"] = "屋顶", ["floor"] = "地板",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static string? ClassifySharedGroup(string path) => Classify(PathIndex.ParsePath(path));
    internal static string? ClassifyLayer(string name) =>
        ClassifyFileName(name, LayoutTypes) ?? ClassifyFileName(name);

    private static string? ClassifyFileName(string path, FrozenDictionary<string, string>? vocabulary = null)
    {
        var name = Path.GetFileNameWithoutExtension(path.AsSpan());
        var terms = (vocabulary ?? FileTypes).GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var range in name.Split('_'))
        {
            var token = name[range];
            int letters = 0;
            while (letters < token.Length && char.IsAsciiLetter(token[letters])) letters++;
            if (terms.TryGetValue(token[..letters], out var title)) return title;
        }
        return null;
    }
}
