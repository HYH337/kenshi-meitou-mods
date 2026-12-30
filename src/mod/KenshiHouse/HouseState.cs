#nullable enable
// KenshiHouse 状态、快照视图与命令。
using System;
using System.Collections.Generic;
using System.IO;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace KenshiHouse;

public sealed record HouseGoodView(string ItemId, string Name, int PerDay);

// 可“花钱直接建”的在建工地（已占领城镇半径内的玩家工地）：Id = BuildSite.Id，Cost = 未交材料按市场基价折算的猫咪
public sealed record HousePaySiteView(string Id, int Cost);

public sealed record HouseTownView(
    int Site,
    string Name,
    int Tier,             // 0..5：0-2 = 村/军事据点 1-3 级；3-5 = 镇/要塞 1-3 级
    byte Kind,            // 0 = 村/镇（民用） 1 = 军事据点/要塞
    double Pop,           // 当前人口（随游戏时间增长，上限见 PopCap）
    int PopCap,           // 最大居民数（= 床位总数；也是人口增长上限）
    int ReqPop,           // 升级所需人口（当前档）；已满级为 0
    int UpgradeCost,      // 升到下一档的猫咪费用；已是最高档为 0
    string OwnerFactionName, // 当前所属帮派名（切换后为玩家派系名）
    int ActualResidents,  // 实际居民数（镇内存活的城镇居民数）
    int MovingCurrent,    // 移动人口：当前（收税队伍/巡游商队）
    int MovingDesired,    // 移动人口：上限
    int MovingPopulation, // 移动人口数量（移动中的人数）
    int Houses,           // 建筑：房屋数（含玩家在本镇新建）
    int Turrets,          // 建筑：炮塔数
    int Gates,            // 建筑：城门数
    int Research,         // 建筑：最高研究科技等级
    string FactionName,
    string OriginalFactionId,
    float X,
    float Z,
    int Parent,
    int ManualParent,
    byte TaxMode,
    string GoodsItem,
    int TaxMoneyPerDay,
    double NextTaxHours,
    bool Switched,
    bool Respawned,
    IReadOnlyList<HouseGoodView> Goods,
    IReadOnlyList<(string ItemId, int Count)> PendingGoods,
    int PendingTotal,
    int RuinedBuildings,
    int RepairCost);

// 进入破损聚落范围时弹出的“是否占领”提示。
public sealed record HousePromptView(
    int Site,
    string Name,
    string TypeLabel,
    int RuinedBuildings,
    int RepairCost);

public sealed class HousePanelState
{
    public IReadOnlyList<HouseTownView> Towns { get; }

    public HousePromptView? Prompt { get; }

    // 「城镇居民」派系的索引：UI 用它判断右键菜单里是否给该角色加「对话」项
    public int TownsfolkFaction { get; }

    // 可用“花钱直接建”的工地列表
    public IReadOnlyList<HousePaySiteView> PaySites { get; }

    public HousePanelState(IReadOnlyList<HouseTownView> towns, HousePromptView? prompt, int townsfolkFaction, IReadOnlyList<HousePaySiteView>? paySites = null)
    {
        Towns = towns;
        Prompt = prompt;
        TownsfolkFaction = townsfolkFaction;
        PaySites = paySites ?? Array.Empty<HousePaySiteView>();
    }
}

internal sealed class HousePanelCodec : ISnapshotExtraCodec<HousePanelState>
{
    public void Write(BinaryWriter w, HousePanelState extra)
    {
        w.Write(extra.Towns.Count);
        foreach (HouseTownView t in extra.Towns)
        {
            w.Write(t.Site);
            w.Write(t.Name);
            w.Write(t.Tier);
            w.Write(t.Kind);
            w.Write(t.Pop);
            w.Write(t.PopCap);
            w.Write(t.ReqPop);
            w.Write(t.UpgradeCost);
            w.Write(t.OwnerFactionName);
            w.Write(t.ActualResidents);
            w.Write(t.MovingCurrent);
            w.Write(t.MovingDesired);
            w.Write(t.MovingPopulation);
            w.Write(t.Houses);
            w.Write(t.Turrets);
            w.Write(t.Gates);
            w.Write(t.Research);
            w.Write(t.FactionName);
            w.Write(t.OriginalFactionId);
            w.Write(t.X);
            w.Write(t.Z);
            w.Write(t.Parent);
            w.Write(t.ManualParent);
            w.Write(t.TaxMode);
            w.Write(t.GoodsItem);
            w.Write(t.TaxMoneyPerDay);
            w.Write(t.NextTaxHours);
            w.Write(t.Switched);
            w.Write(t.Respawned);
            w.Write(t.Goods.Count);
            foreach (HouseGoodView g in t.Goods)
            {
                w.Write(g.ItemId);
                w.Write(g.Name);
                w.Write(g.PerDay);
            }
            w.Write(t.PendingGoods.Count);
            foreach ((string item, int count) in t.PendingGoods)
            {
                w.Write(item);
                w.Write(count);
            }
            w.Write(t.PendingTotal);
            w.Write(t.RuinedBuildings);
            w.Write(t.RepairCost);
        }
        w.Write(extra.Prompt != null);
        if (extra.Prompt != null)
        {
            HousePromptView p = extra.Prompt;
            w.Write(p.Site);
            w.Write(p.Name);
            w.Write(p.TypeLabel);
            w.Write(p.RuinedBuildings);
            w.Write(p.RepairCost);
        }
        w.Write(extra.TownsfolkFaction);
        w.Write(extra.PaySites.Count);
        foreach (HousePaySiteView ps in extra.PaySites)
        {
            w.Write(ps.Id);
            w.Write(ps.Cost);
        }
    }

    public HousePanelState Read(BinaryReader r)
    {
        int n = r.ReadInt32();
        var towns = new List<HouseTownView>(n);
        for (int i = 0; i < n; i++)
        {
            int site = r.ReadInt32();
            string name = r.ReadString();
            int tier = r.ReadInt32();
            byte kind = r.ReadByte();
            double pop = r.ReadDouble();
            int popCap = r.ReadInt32();
            int reqPop = r.ReadInt32();
            int upgradeCost = r.ReadInt32();
            string ownerFactionName = r.ReadString();
            int actualResidents = r.ReadInt32();
            int movingCurrent = r.ReadInt32();
            int movingDesired = r.ReadInt32();
            int movingPopulation = r.ReadInt32();
            int houses = r.ReadInt32();
            int turrets = r.ReadInt32();
            int gates = r.ReadInt32();
            int research = r.ReadInt32();
            string factionName = r.ReadString();
            string originalFactionId = r.ReadString();
            float x = r.ReadSingle();
            float z = r.ReadSingle();
            int parent = r.ReadInt32();
            int manualParent = r.ReadInt32();
            byte taxMode = r.ReadByte();
            string goodsItem = r.ReadString();
            int money = r.ReadInt32();
            double next = r.ReadDouble();
            bool switched = r.ReadBoolean();
            bool respawned = r.ReadBoolean();
            int goodsCount = r.ReadInt32();
            var goods = new List<HouseGoodView>(goodsCount);
            for (int g = 0; g < goodsCount; g++)
            {
                string itemId = r.ReadString();
                string gname = r.ReadString();
                int perDay = r.ReadInt32();
                goods.Add(new HouseGoodView(itemId, gname, perDay));
            }
            int pendingCount = r.ReadInt32();
            var pending = new List<(string, int)>(pendingCount);
            for (int p = 0; p < pendingCount; p++)
            {
                string itemId = r.ReadString();
                int count = r.ReadInt32();
                pending.Add((itemId, count));
            }
            int pendingTotal = r.ReadInt32();
            int ruined = r.ReadInt32();
            int repairCost = r.ReadInt32();
            towns.Add(new HouseTownView(site, name, tier, kind, pop, popCap, reqPop, upgradeCost, ownerFactionName, actualResidents, movingCurrent, movingDesired, movingPopulation, houses, turrets, gates, research, factionName, originalFactionId, x, z, parent, manualParent,
                taxMode, goodsItem, money, next, switched, respawned, goods, pending, pendingTotal, ruined, repairCost));
        }
        HousePromptView? prompt = null;
        if (r.ReadBoolean())
        {
            int ps = r.ReadInt32();
            string pname = r.ReadString();
            string ptype = r.ReadString();
            int pruined = r.ReadInt32();
            int pcost = r.ReadInt32();
            prompt = new HousePromptView(ps, pname, ptype, pruined, pcost);
        }
        int townsfolkFaction = r.ReadInt32();
        int payCount = r.ReadInt32();
        var paySites = new List<HousePaySiteView>(payCount);
        for (int i = 0; i < payCount; i++)
        {
            string pid = r.ReadString();
            int pcost = r.ReadInt32();
            paySites.Add(new HousePaySiteView(pid, pcost));
        }
        return new HousePanelState(towns, prompt, townsfolkFaction, paySites);
    }
}

// 修改某城镇的税收方式：Mode 0=钱 1=货物；GoodsItem 为货物税选中的物品记录 id（钱税时可为空）。
public sealed record HouseTaxCommand(int Site, byte Mode, string GoodsItem) : SimCommand, IPausedCommand;

// 手动挂靠：Parent = -1 自动，-2 解除挂靠，>=0 指定父据点（site 索引）。
public sealed record HouseAttachCommand(int Site, int Parent) : SimCommand, IPausedCommand;

// 废墟弹窗：占领 / 暂不。
public sealed record HouseOccupyCommand(int Site) : SimCommand, IPausedCommand;

public sealed record HouseDeclineCommand(int Site) : SimCommand, IPausedCommand;

// 管理界面：花猫咪修复该城镇内所有破损建筑。
public sealed record HouseRepairCommand(int Site) : SimCommand, IPausedCommand;

// 管理界面：人口已满时花猫咪确认升级（村/据点 1→2→3 → 镇/要塞 1→2→3）。
public sealed record HouseUpgradeCommand(int Site) : SimCommand, IPausedCommand;

// 右键工地「花钱直接建」：扣猫咪（未交材料 × 市场基价）后立即完工。
public sealed record HousePayBuildCommand(string BuildId) : SimCommand, IPausedCommand;

// 右键菜单「对话」：让玩家角色(第一选中者)与城镇居民(target)开始交谈（走自定义对话事件，不走事件 1，避免被标成“可对话”黄色高亮）。
public sealed record HouseTalkCommand(int TalkerSlot, int TalkerGen, int TargetSlot, int TargetGen) : SimCommand, IPausedCommand;
