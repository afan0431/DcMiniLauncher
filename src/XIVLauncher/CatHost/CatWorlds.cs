namespace XIVLauncher.CatHost;

/// <summary>
///     国服服务器表: 代号（拼音, 与游戏内部代号只差大小写和末尾数字, 见 <see cref="CatAutoEnter.WorldMatches" />）、中文名、所在大区。
///     自动进入角色用它给角色列表补中文服务器名, 并判断角色所在的服务器属于哪个大区
/// </summary>
internal static class CatWorlds
{
    private const string LU_XING_NIAO = "陆行鸟";
    private const string MO_GU_LI     = "莫古力";
    private const string MAO_XIAO_PANG = "猫小胖";
    private const string DOU_DOU_CHAI = "豆豆柴";

    /// <summary>全部国服服务器</summary>
    public static IReadOnlyList<CatAutoEnterWorld> All { get; } =
    [
        new("LaNuoXiYa", "拉诺西亚", LU_XING_NIAO),
        new("HuanYingQunDao", "幻影群岛", LU_XING_NIAO),
        new("ShenYiZhiDi", "神意之地", LU_XING_NIAO),
        new("HongYuHai", "红玉海", LU_XING_NIAO),
        new("MengYaChi", "萌芽池", LU_XING_NIAO),
        new("YuZhouHeYin", "宇宙和音", LU_XING_NIAO),
        new("WoXianXiRan", "沃仙曦染", LU_XING_NIAO),
        new("ChenXiWangZuo", "晨曦王座", LU_XING_NIAO),

        new("BaiYinXiang", "白银乡", MO_GU_LI),
        new("BaiJinHuanXiang", "白金幻象", MO_GU_LI),
        new("ShenQuanHen", "神拳痕", MO_GU_LI),
        new("ChaoFengTing", "潮风亭", MO_GU_LI),
        new("LvRenZhanQiao", "旅人栈桥", MO_GU_LI),
        new("FuXiaoZhiJian", "拂晓之间", MO_GU_LI),
        new("LongChaoShenDian", "龙巢神殿", MO_GU_LI),
        new("MengYuBaoJing", "梦羽宝境", MO_GU_LI),

        new("ZiShuiZhanQiao", "紫水栈桥", MAO_XIAO_PANG),
        new("YanXia", "延夏", MAO_XIAO_PANG),
        new("JingYuZhuangYuan", "静语庄园", MAO_XIAO_PANG),
        new("MoDuNa", "摩杜纳", MAO_XIAO_PANG),
        new("HaiMaoChaWu", "海猫茶屋", MAO_XIAO_PANG),
        new("RouFengHaiWan", "柔风海湾", MAO_XIAO_PANG),
        new("HuPoYuan", "琥珀原", MAO_XIAO_PANG),

        new("ShuiJingTa", "水晶塔", DOU_DOU_CHAI),
        new("YinLeiHu", "银泪湖", DOU_DOU_CHAI),
        new("TaiYangHaiAn", "太阳海岸", DOU_DOU_CHAI),
        new("YiXiuJiaDe", "伊修加德", DOU_DOU_CHAI),
        new("HongChaChuan", "红茶川", DOU_DOU_CHAI)
    ];
}
