#nullable enable
// KenshiHouse 模拟系统：占领判定、城镇版本切换、城镇居民重刷、税收结算、快照发布与存档。
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace KenshiHouse;

internal sealed class HouseTownState
{
    public int Site;
    public int Tier;                // 0..5：0-2 = 村/军事据点 1-3 级；3-5 = 镇/要塞 1-3 级
    public byte Kind = 255;         // 0 = 村/镇（民用） 1 = 军事据点/要塞；255 = 旧存档未定（按原城镇记录类型补算）
    public double Pop;              // 人口（每档有上限，随游戏时间增长）
    public double PopAt;            // 上次结算人口时的 GameHours
    public string Name = "";
    public string OriginalFactionId = "";
    public double CapturedAt;
    public double LastTax;
    public byte TaxMode;            // 0 钱税, 1 货物税
    public string GoodsItem = "";
    public int ManualParent = -1;   // -1 自动, -2 无, >=0 指定父据点
    public bool Switched;
    public bool Respawned;
    public Dictionary<string, int> PendingGoods = new Dictionary<string, int>(StringComparer.Ordinal);
    // 运行期缓存（不存档）：实际居民数/移动人口（收税队伍）/建筑计数
    public int ActualResidents;
    public int Civilians;          // 实际居民里“非守卫/非商人”的平民数（到镇补刷到人口值用）
    public int Beds;               // 最大居民数 = 镇内床位总数（不含囚犯笼）
    public int MovingCurrent;
    public int MovingDesired;
    public int MovingPopulation;
    public int Houses;
    public int Turrets;
    public int Gates;
    public int Research;
    // 运行期缓存（不存档）：重刷时用到的守卫/居民模板副本与住处，升级时用来补刷人
    public string GuardTplId = "";
    public string ResTplId = "";
    public string GuardHomeKey = "";
    public string ResHomeKey = "";
}

internal static class HouseLogic
{
    public const float AutoAttachRange = 10000f; // 1000 米（10 单位 = 1 米）
    public const double TaxPeriodHours = 24.0;
    public const int GoodsPerBuildingPerDay = 10;

    // ---- 占领城镇的成长体系：类型(村/镇 或 军事据点/要塞) × 档次 0..5 ----
    public const int TierMax = 5;
    // 钱税/天（0-2 = 村/军事据点 1-3 级，3-5 = 镇/要塞 1-3 级）
    private static readonly int[] MoneyCivilian = { 200, 400, 700, 1200, 1800, 3000 };
    private static readonly int[] MoneyMilitary = { 200, 400, 700, 1200, 1800, 3000 };
    // 升级所需人口（从 tier 升到 tier+1）；最大居民数/人口上限改由床位数决定（HouseTownState.Beds）
    private static readonly int[] ReqPopCivilian = { 10, 20, 40, 70, 100, 140 };
    private static readonly int[] ReqPopMilitary = { 8, 16, 30, 55, 80, 110 };
    private static readonly double[] GrowByTier = { 2.0, 3.0, 4.0, 6.0, 8.0, 10.0 }; // 人口/游戏天（每天 24 小时）
    private static readonly int[] UpgradeCosts = { 500, 1500, 3000, 6000, 12000 }; // tier→tier+1 的猫咪费用

    public static int GradeOf(int tier)
    {
        return Math.Clamp(tier, 0, TierMax) % 3 + 1;
    }

    public static bool Evolved(int tier)
    {
        return Math.Clamp(tier, 0, TierMax) >= 3;
    }

    public static string KindName(int kind, int tier)
    {
        if (kind == 1)
        {
            return Evolved(tier) ? "要塞" : "军事据点";
        }
        return Evolved(tier) ? "镇" : "村";
    }

    public static string ShortTag(int kind, int tier)
    {
        string head = kind == 1 ? (Evolved(tier) ? "塞" : "据") : (Evolved(tier) ? "镇" : "村");
        return head + GradeOf(tier).ToString();
    }

    public static int MoneyByTier(int kind, int tier)
    {
        return (kind == 1 ? MoneyMilitary : MoneyCivilian)[Math.Clamp(tier, 0, TierMax)];
    }

    public static int UpgradePopReq(int kind, int tier)
    {
        if (tier < 0 || tier >= TierMax)
        {
            return 0;
        }
        return (kind == 1 ? ReqPopMilitary : ReqPopCivilian)[Math.Clamp(tier, 0, TierMax)];
    }

    public static double PopPerDay(int tier)
    {
        return GrowByTier[Math.Clamp(tier, 0, TierMax)];
    }

    public static int UpgradeCost(int tier)
    {
        return tier >= 0 && tier < TierMax ? UpgradeCosts[tier] : 0;
    }

    // 类型按原城镇记录类型：军事/监狱/奴隶营 → 军事据点（Kind=1），其余 → 村（Kind=0）
    public static int KindOfTownType(TownType type)
    {
        return type == TownType.Military || type == TownType.Prison || type == TownType.SlaveCamp ? 1 : 0;
    }

    // 升级建筑要求（从 tier 升到 tier+1）：(房屋, 炮塔, 城门, 研究科技等级)
    private static readonly (int Houses, int Turrets, int Gates, int Research)[] ReqByTier =
    {
        (2, 0, 0, 0), // 村/据点1→2：房屋 ≥ 2
        (3, 2, 0, 0), // 村/据点2→3：房屋 ≥ 3 且 炮塔 ≥ 2
        (5, 0, 1, 0), // 村/据点3→镇/要塞1：房屋 ≥ 5 且 城门 ≥ 1
        (5, 5, 1, 0), // 镇/要塞1→2：房屋 ≥ 5 且 城门 ≥ 1 且 炮塔 ≥ 5
        (5, 7, 1, 4), // 镇/要塞2→3：房屋 ≥ 5 且 城门 ≥ 1 且 炮塔 ≥ 7 且 研究 ≥ 4
    };

    public static (int Houses, int Turrets, int Gates, int Research) RequirementFor(int tier)
    {
        return tier >= 0 && tier < ReqByTier.Length ? ReqByTier[tier] : default;
    }

    public static int LevelOf(int houses, int turrets, int gates, int research)
    {
        bool gate = gates > 0;
        bool res4 = research >= 4;
        bool house5 = houses >= 5;
        if (gate && res4 && house5 && turrets >= 7)
        {
            return 3;
        }
        if (gate && ((res4 || house5) || turrets >= 5))
        {
            return 2;
        }
        if (!gate && research < 2 && houses < 2 && turrets < 4)
        {
            return 0;
        }
        return 1;
    }

    public static int ComputeLevel(GameDatabase db, TownSite site)
    {
        int houses = 0, turrets = 0, gates = 0, research = 0;
        var cache = new Dictionary<string, GameRecord?>(StringComparer.Ordinal);
        foreach (TownBuilding b in site.Buildings)
        {
            if (b.Destroyed)
            {
                continue;
            }
            GameRecord? rec = db.Find(b.BuildingId);
            GameRecord? fn = rec != null ? TownBuildings.FunctionOf(db, rec, cache) : null;
            int function = fn?.GetInt("function", -1) ?? b.Function;
            if (b.IsWall || function == 20)
            {
                continue; // 墙
            }
            if (b.IsGate || function == 21)
            {
                gates++;
                continue;
            }
            if (function == 12)
            {
                turrets++;
                continue;
            }
            if (function == 3)
            {
                research = Math.Max(research, fn?.GetInt("tech level") ?? 0);
            }
            if (b.HasInterior)
            {
                houses++;
            }
        }
        return LevelOf(houses, turrets, gates, research);
    }

    public static MachineData? MachineOf(GameDatabase db, string buildingId, Dictionary<string, MachineData?> cache)
    {
        if (cache.TryGetValue(buildingId, out MachineData? md))
        {
            return md;
        }
        GameRecord? rec = db.Find(buildingId);
        md = rec != null && rec.Type == FcsRecordType.Building ? MachineData.From(db, rec) : null;
        cache[buildingId] = md;
        return md;
    }

    public static string? ProductOf(GameDatabase db, TownBuilding b, Dictionary<string, MachineData?> cache)
    {
        if (b.Destroyed)
        {
            return null;
        }
        MachineData? md = MachineOf(db, b.BuildingId, cache);
        if (md == null || !md.Output.HasValue)
        {
            return null;
        }
        if (!(md.IsProductionBuilding || md.IsProducer || md.IsFurnace || md.IsCrafting || md.Farm != null))
        {
            return null;
        }
        string item = md.Output.Value.Item;
        if (db.Find(item) == null)
        {
            return null;
        }
        return item;
    }

    public static List<HouseGoodView> GoodsOf(GameDatabase db, TownSite site, Dictionary<string, MachineData?> cache)
    {
        var byItem = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (TownBuilding b in site.Buildings)
        {
            string? item = ProductOf(db, b, cache);
            if (item == null)
            {
                continue;
            }
            byItem[item] = byItem.GetValueOrDefault(item) + GoodsPerBuildingPerDay;
        }
        var list = new List<HouseGoodView>();
        foreach (var kv in byItem.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            string name = db.Find(kv.Key)?.Name ?? kv.Key;
            list.Add(new HouseGoodView(kv.Key, name, kv.Value));
        }
        return list;
    }

    public static int GoodsPerDayFor(GameDatabase db, TownSite site, string itemId, Dictionary<string, MachineData?> cache)
    {
        int total = 0;
        foreach (TownBuilding b in site.Buildings)
        {
            if (ProductOf(db, b, cache) == itemId)
            {
                total += GoodsPerBuildingPerDay;
            }
        }
        return total;
    }
}

internal sealed class HouseSystem : ITickSystem, IWorldReady, IPausedCommandHandler, ISnapshotSource, IModSaveData
{
    private const double TaxPeriodHours = HouseLogic.TaxPeriodHours;
    public const int RepairCostPerBuilding = 200;

    private readonly PopulationData _data;
    private readonly Action<string> _log;
    private readonly Action<SimCommand>? _enqueue;
    private readonly Dictionary<int, HouseTownState> _states = new Dictionary<int, HouseTownState>();
    private readonly HashSet<int> _seenArmed = new HashSet<int>();
    private readonly Dictionary<string, MachineData?> _machines = new Dictionary<string, MachineData?>(StringComparer.Ordinal);
    private readonly List<Vector2> _playerSpots = new List<Vector2>();
    private readonly Dictionary<int, int> _loadedTicks = new Dictionary<int, int>();
    private readonly HashSet<int> _seenArmedVisit = new HashSet<int>();

    private sealed class CaravanRun
    {
        public int PlatoonId = -1;
        public int SquadId = -1;
        public int WaitTicks;
        public int ActiveTicks;
    }

    private readonly Dictionary<int, CaravanRun> _caravans = new Dictionary<int, CaravanRun>();
    private readonly Dictionary<int, double> _nextCaravanAt = new Dictionary<int, double>();
    private int _promptSite = -1;
    private readonly HashSet<int> _dismissed = new HashSet<int>();

    private static readonly MethodInfo? SpawnTownSquadMethod = typeof(PopulationSystem).GetMethod("SpawnTownSquad", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? SpawnBarSquadMethod = typeof(PopulationSystem).GetMethod("SpawnBarSquad", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? ResidentPlansMethod = typeof(PopulationSystem).GetMethod("ResidentPlans", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? TownLoadedMethod = typeof(PopulationSystem).GetMethod("TownLoaded", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? BuildTownsField = typeof(ConstructionSystem).GetField("_towns", BindingFlags.Instance | BindingFlags.NonPublic);
    // ConstructionSystem.Finish(World, BuildSite)（private）：把工地立即完工（花钱直接建用）
    private static readonly MethodInfo? ConstructionFinishMethod = typeof(ConstructionSystem).GetMethod("Finish", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(World), typeof(BuildSite) }, null);
    // DialogueSystem.Start(World, npc, player, event, quiet, playerStarted, seat)（internal）
    private static readonly MethodInfo? DialogueStartMethod = typeof(Meitou.Simulation.Dialogue.DialogueSystem)
        .GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new[] { typeof(World), typeof(CharacterId), typeof(CharacterId), typeof(int), typeof(bool), typeof(bool), typeof(int) }, null);
    // DialogueSystem.Say(World, npcSlot, targetSlot, event)（internal）：触发一次视线/事件气泡（调试用）
    private static readonly MethodInfo? DialogueSayMethod = typeof(Meitou.Simulation.Dialogue.DialogueSystem)
        .GetMethod("Say", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new[] { typeof(World), typeof(int), typeof(int), typeof(int) }, null);
    // DialogueSystem.SetOf(World, slot)（internal）：取角色的对话集合（调试用）
    private static readonly MethodInfo? DialogueSetOfMethod = typeof(Meitou.Simulation.Dialogue.DialogueSystem)
        .GetMethod("SetOf", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new[] { typeof(World), typeof(int) }, null);

    public static volatile HouseSystem? Current;

    private volatile World? _world;
    private volatile string? _pendingDebug;
    private volatile string _debugResult = "";

    public HouseSystem(PopulationData data, Action<string> log, Action<SimCommand>? enqueue = null)
    {
        _data = data;
        _log = log;
        _enqueue = enqueue;
        Current = this;
    }

    public string DebugRequest(string verb)
    {
        if (_debugResult.Length == 0 && _pendingDebug == null)
        {
            _pendingDebug = verb;
        }
        for (int i = 0; i < 150; i++)
        {
            Thread.Sleep(5);
            string r = _debugResult;
            if (r.Length > 0)
            {
                _debugResult = "";
                return r;
            }
        }
        return "requested (call again for the answer)";
    }

    // ---------------------------------------------------------------- lifecycle

    public void Ready(World world, bool fromSave)
    {
        _world = world;
        _playerSpots.Clear();
        _loadedTicks.Clear();
        _seenArmedVisit.Clear();
        _promptSite = -1;
        _dismissed.Clear();
        if (!fromSave)
        {
            _states.Clear();
            _seenArmed.Clear();
        }
        // 去掉失效的站点
        foreach (int site in _states.Keys.Where(s => s < 0 || s >= _data.Sites.Count).ToList())
        {
            _states.Remove(site);
        }
        foreach (int site in _seenArmed.Where(s => s < 0 || s >= _data.Sites.Count).ToList())
        {
            _seenArmed.Remove(site);
        }
        // 旧存档（v1）迁移：类型按原城镇记录类型补算，人口计时从现在开始
        foreach (HouseTownState st in _states.Values)
        {
            if (st.Kind > 1)
            {
                TownType tt = _data.Sites[st.Site].Town.Type;
                st.Kind = (byte)HouseLogic.KindOfTownType(tt);
            }
            st.Tier = Math.Clamp(st.Tier, 0, HouseLogic.TierMax);
            if (!(st.PopAt > 0.0) || st.PopAt > world.GameHours)
            {
                st.PopAt = world.GameHours;
            }
            st.Pop = Math.Max(0.0, st.Beds > 0 ? Math.Min(st.Pop, st.Beds) : st.Pop);
        }
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            if (commands[i] is HouseTaxCommand tax)
            {
                if (_states.TryGetValue(tax.Site, out HouseTownState? st))
                {
                    st.TaxMode = tax.Mode == 1 ? (byte)1 : (byte)0;
                    st.GoodsItem = tax.GoodsItem ?? "";
                }
            }
            else if (commands[i] is HouseOccupyCommand occupy)
            {
                if (!_states.ContainsKey(occupy.Site) && occupy.Site >= 0 && occupy.Site < _data.Sites.Count)
                {
                    TownSite osite = _data.Sites[occupy.Site];
                    int ofaction = _data.FactionOfSite(occupy.Site);
                    if (IsRuinPromptCandidate(world, occupy.Site, osite))
                    {
                        Capture(world, occupy.Site, osite, ofaction);
                    }
                }
                if (_promptSite == occupy.Site)
                {
                    _promptSite = -1;
                }
            }
            else if (commands[i] is HouseDeclineCommand decline)
            {
                _dismissed.Add(decline.Site);
                if (_promptSite == decline.Site)
                {
                    _promptSite = -1;
                }
            }
            else if (commands[i] is HouseRepairCommand repair)
            {
                RepairTownBuildings(world, repair.Site);
            }
            else if (commands[i] is HouseAttachCommand attach)
            {
                if (_states.TryGetValue(attach.Site, out HouseTownState? st))
                {
                    int parent = attach.Parent;
                    if (parent >= 0)
                    {
                        if (parent == attach.Site || !_states.TryGetValue(parent, out HouseTownState? pst) || pst.Tier <= st.Tier)
                        {
                            continue;
                        }
                    }
                    st.ManualParent = parent;
                }
            }
            else if (commands[i] is HouseTalkCommand talk)
            {
                TryStartTownsfolkTalk(world, talk.TalkerSlot, talk.TalkerGen, talk.TargetSlot, talk.TargetGen);
            }
            else if (commands[i] is HouseUpgradeCommand upg)
            {
                TryUpgradeTown(world, upg.Site);
            }
            else if (commands[i] is HousePayBuildCommand pay)
            {
                TryPayBuild(world, pay.BuildId);
            }
        }
    }

    // ---- 花钱直接建：已占领城镇半径内的玩家在建工地，按未交材料×市场基价折算猫咪，付钱立即完工 ----
    private int PayCostOf(World world, BuildSite site)
    {
        Market? market = world.SystemOf<TradeSystem>()?.Market(world);
        double total = 0.0;
        foreach (MaterialSlot slot in site.Materials)
        {
            float rem = slot.Required - slot.Delivered;
            if (rem <= 0f)
            {
                continue;
            }
            int unit = 0;
            ItemInstance? it = _data.Items.Create(slot.Item, 1);
            if (it != null && market != null)
            {
                unit = market.BaseValue(it);
            }
            if (unit <= 0)
            {
                unit = _data.Db.Find(slot.Item)?.GetInt("value", 0) ?? 0;
            }
            total += rem * unit;
        }
        return total <= 0.0 ? 0 : (int)Math.Ceiling(total);
    }

    private bool InOccupiedTown(Vector3 pos)
    {
        foreach (HouseTownState st in _states.Values)
        {
            if (!st.Switched || st.Site < 0 || st.Site >= _data.Sites.Count)
            {
                continue;
            }
            TownSite site = _data.Sites[st.Site];
            float dx = pos.X - site.Position.X;
            float dz = pos.Z - site.Position.Z;
            float r = site.Town.Radius;
            if (dx * dx + dz * dz <= r * r)
            {
                return true;
            }
        }
        return false;
    }

    private void RebuildPaySites(World world)
    {
        var list = new List<HousePaySiteView>();
        if (_states.Count > 0)
        {
            foreach (BuildSite bs in world.Buildings.All)
            {
                if (bs.Owner != _data.PlayerFaction || bs.Complete || bs.Destroyed || bs.Upgrading || bs.Ruined || bs.TownBuilt)
                {
                    continue;
                }
                if (!InOccupiedTown(bs.Position))
                {
                    continue;
                }
                list.Add(new HousePaySiteView(bs.Id, PayCostOf(world, bs)));
            }
        }
        _paySites = list;
    }

    private void TryPayBuild(World world, string buildId)
    {
        BuildSite? site = world.Buildings.Find(buildId);
        if (site == null || site.Owner != _data.PlayerFaction || site.Complete || site.Destroyed || site.Upgrading || site.Ruined)
        {
            return;
        }
        if (!InOccupiedTown(site.Position))
        {
            return;
        }
        int cost = PayCostOf(world, site);
        if (world.Player.Money < cost)
        {
            try
            {
                world.Post("花钱直接建需要 c." + cost + "，猫咪不足。");
            }
            catch
            {
            }
            return;
        }
        world.Player.Money -= cost;
        foreach (MaterialSlot slot in site.Materials)
        {
            slot.Delivered = slot.Required;
        }
        site.Progress = site.Target;
        ConstructionSystem? cs = world.SystemOf<ConstructionSystem>();
        bool ok = false;
        if (cs != null && ConstructionFinishMethod != null)
        {
            try
            {
                ConstructionFinishMethod.Invoke(cs, new object[] { world, site });
                ok = true;
            }
            catch (Exception e)
            {
                _log("pay-build finish failed: " + e.Message);
            }
        }
        _log("pay-build: " + site.Record + " id=" + buildId + " cost=" + cost + " ok=" + ok);
        try
        {
            world.Post("直接建成：" + site.Name + "（花费 c." + cost + "）。");
        }
        catch
        {
        }
    }

    // 人口已满 + 猫咪足够 → 升一档（村/据点 1-3 → 镇/要塞 1-3），并补刷 1 队守卫 + 1 队居民
    private bool TryUpgradeTown(World world, int site)
    {
        if (!_states.TryGetValue(site, out HouseTownState? st) || st.Tier >= HouseLogic.TierMax || site < 0 || site >= _data.Sites.Count)
        {
            return false;
        }
        double cap = HouseLogic.UpgradePopReq(st.Kind, st.Tier);
        if (st.Pop < cap - 0.001)
        {
            return false;
        }
        (int rqH, int rqT, int rqG, int rqR) = HouseLogic.RequirementFor(st.Tier);
        if (st.Houses < rqH || st.Turrets < rqT || st.Gates < rqG || st.Research < rqR)
        {
            try
            {
                world.Post("升级 " + st.Name + " 需要达到建筑要求（房屋 " + rqH + "，炮塔 " + rqT + "，城门 " + rqG + "，研究 " + rqR + "）。");
            }
            catch
            {
            }
            return false;
        }
        int cost = HouseLogic.UpgradeCost(st.Tier);
        if (world.Player.Money < cost)
        {
            try
            {
                world.Post("升级 " + st.Name + " 需要 c." + cost + "，猫咪不足。");
            }
            catch
            {
            }
            return false;
        }
        world.Player.Money -= cost;
        st.Tier++;
        string name = HouseLogic.KindName(st.Kind, st.Tier) + " " + HouseLogic.GradeOf(st.Tier) + "级";
        _log("town upgraded: " + st.Name + " site=" + site + " tier=" + st.Tier + " (" + name + ") cost=" + cost);
        try
        {
            world.Post("城镇升级：" + st.Name + " → " + name + "（花费 c." + cost + "）。");
        }
        catch
        {
        }
        PopulationSystem? pop = world.SystemOf<PopulationSystem>();
        if (pop != null)
        {
            try
            {
                SpawnUpgradeTownsfolk(world, pop, st, 1);
            }
            catch (Exception e)
            {
                _log("upgrade spawn failed: " + e.Message);
            }
        }
        return true;
    }

    // 升级/高等级补刷城镇居民：1 队守卫 + 1 队居民（模板/住处靠 RespawnTownsfolk 缓存的 *TplId/*HomeKey）
    private int SpawnUpgradeTownsfolk(World world, PopulationSystem pop, HouseTownState st, int pairs)
    {
        int s = st.Site;
        if (!st.Respawned || s < 0 || s >= _data.Sites.Count || !TownLoaded(pop, s) || SpawnTownSquadMethod == null)
        {
            return 0;
        }
        TownSite site = _data.Sites[s];
        GameRecord? variantRec = _data.Db.Find(HouseData.VariantIdFor(site.Record.Id));
        if (variantRec == null)
        {
            return 0;
        }
        TownData playerVersion = TownData.From(variantRec);
        TownData folkVersion = playerVersion with { Faction = HouseData.TownsfolkFactionId };
        int spawned = 0;
        _data.SetReplacement(s, folkVersion);
        try
        {
            for (int i = 0; i < pairs; i++)
            {
                spawned += SpawnCachedFolkSquad(world, pop, st, site, st.GuardTplId, st.GuardHomeKey);
                spawned += SpawnCachedFolkSquad(world, pop, st, site, st.ResTplId, st.ResHomeKey);
            }
        }
        finally
        {
            _data.SetReplacement(s, playerVersion);
        }
        return spawned;
    }

    private int SpawnCachedFolkSquad(World world, PopulationSystem pop, HouseTownState st, TownSite site, string tplId, string homeKey)
    {
        if (string.IsNullOrEmpty(tplId) || string.IsNullOrEmpty(homeKey))
        {
            return 0;
        }
        GameRecord? copyRec = _data.Db.Find(tplId);
        if (copyRec == null || copyRec.Type != FcsRecordType.SquadTemplate)
        {
            return 0;
        }
        TownBuilding? home = null;
        foreach (TownBuilding b in site.Buildings)
        {
            if (b.Key == homeKey)
            {
                home = b;
                break;
            }
        }
        if (home == null)
        {
            return 0;
        }
        SquadTemplate tpl = SquadTemplate.From(copyRec) with { Faction = HouseData.TownsfolkFactionId };
        object? r = SpawnTownSquadMethod!.Invoke(pop, new object?[] { world, site, tpl, home, CharacterSpawnKind.Town, true, null });
        if (r == null)
        {
            return 0;
        }
        RenameTownsfolkSquad(world, r as Squad);
        return 1;
    }

    // 统计城镇建筑：房屋(有内饰/非墙门)、炮塔(function 12)、城门、研究最高科技等级；
    // 计入据点自身未损毁建筑 + 玩家在本镇半径内新建的已完工建筑
    private void MeasureTown(World world, TownSite site, out int houses, out int turrets, out int gates, out int research)
    {
        GameDatabase db = _data.Db;
        houses = 0;
        turrets = 0;
        gates = 0;
        research = 0;
        var cache = new Dictionary<string, GameRecord?>(StringComparer.Ordinal);
        FixtureRegistry? fx = world.Fixtures;
        foreach (TownBuilding b in site.Buildings)
        {
            if (fx != null && fx.IsDestroyed(b))
            {
                continue;
            }
            GameRecord? rec = db.Find(b.BuildingId);
            GameRecord? fn = rec != null ? TownBuildings.FunctionOf(db, rec, cache) : null;
            int function = fn?.GetInt("function", -1) ?? b.Function;
            if (b.IsWall || function == 20)
            {
                continue;
            }
            if (b.IsGate || function == 21)
            {
                gates++;
                continue;
            }
            if (function == 12)
            {
                turrets++;
                continue;
            }
            if (function == 3)
            {
                research = Math.Max(research, fn?.GetInt("tech level") ?? 0);
            }
            if (b.HasInterior)
            {
                houses++;
            }
        }
        float r2 = site.Town.Radius * site.Town.Radius;
        foreach (BuildSite bs in world.Buildings.All)
        {
            if (bs.Owner != _data.PlayerFaction || !bs.Complete || bs.Destroyed)
            {
                continue;
            }
            float dx = bs.Position.X - site.Position.X;
            float dz = bs.Position.Z - site.Position.Z;
            if (dx * dx + dz * dz > r2)
            {
                continue;
            }
            GameRecord? rec = db.Find(bs.Record);
            if (rec == null)
            {
                continue;
            }
            GameRecord? fn = TownBuildings.FunctionOf(db, rec, cache);
            int function = fn?.GetInt("function", -1) ?? -1;
            if (function == 20 || rec.GetBool("links together"))
            {
                continue;
            }
            if (function == 21 || rec.GetBool("is wall gate"))
            {
                gates++;
                continue;
            }
            if (function == 12)
            {
                turrets++;
                continue;
            }
            if (function == 3)
            {
                research = Math.Max(research, fn?.GetInt("tech level") ?? 0);
            }
            if (rec.GetReferences("interior").Count > 0)
            {
                houses++;
            }
        }
    }

    private int _popCountTick;

    private void StepPop(World world)
    {
        double now = world.GameHours;
        bool countNow = ++_popCountTick >= 15;
        if (countNow)
        {
            _popCountTick = 0;
            RebuildPaySites(world);
        }
        int folkCount = _data.FactionIndex(HouseData.TownsfolkFactionId);
        CharacterTable? chars = countNow ? world.Characters : null;
        foreach (HouseTownState st in _states.Values)
        {
            if (countNow && chars != null && st.Switched && st.Site >= 0 && st.Site < _data.Sites.Count)
            {
                TownSite cs = _data.Sites[st.Site];
                float rad = cs.Town.Radius * 1.5f;
                float rad2 = rad * rad;
                int actual = 0;
                int civilians = 0;
                for (int ci = 0; ci < chars.HighWater; ci++)
                {
                    if (!chars.Next[ci].Alive)
                    {
                        continue;
                    }
                    CharacterCold? cc = chars.Cold(ci);
                    if (cc == null || cc.Faction != folkCount)
                    {
                        continue;
                    }
                    Vector3 cp = chars.Next[ci].Position;
                    float dx = cp.X - cs.Position.X;
                    float dz = cp.Z - cs.Position.Z;
                    if (dx * dx + dz * dz <= rad2)
                    {
                        actual++;
                        if (cc.NpcClass != FundamentalType.LawEnforcement && cc.NpcClass != FundamentalType.Military && cc.NpcClass != FundamentalType.Trader)
                        {
                            civilians++;
                        }
                    }
                }
                st.ActualResidents = actual;
                st.Civilians = civilians;
                // 最大居民数 = 镇内床位数（露营床、床都算；囚犯笼是笼子不是床，天然不计）
                int beds = 0;
                IReadOnlyList<BedSpot>? bedSpots = world.Fixtures?.BedSpots;
                if (bedSpots != null)
                {
                    float br2 = cs.Town.Radius * cs.Town.Radius;
                    for (int bi = 0; bi < bedSpots.Count; bi++)
                    {
                        BedSpot bsp = bedSpots[bi];
                        float bdx = bsp.Position.X - cs.Position.X;
                        float bdz = bsp.Position.Z - cs.Position.Z;
                        if (bdx * bdx + bdz * bdz <= br2)
                        {
                            beds++;
                        }
                    }
                }
                st.Beds = beds;
                int moving = 0;
                int desired = 0;
                if (_caravans.TryGetValue(st.Site, out CaravanRun? crun) && crun.SquadId >= 0)
                {
                    Squad? csq = world.Squads.Find(crun.SquadId);
                    if (csq != null && !csq.Dead)
                    {
                        desired = 3;
                        foreach (CharacterId cm in csq.Members)
                        {
                            if (chars.TryResolveNext(cm, out int cslot) && chars.Next[cslot].Alive)
                            {
                                moving++;
                            }
                        }
                    }
                }
                st.MovingCurrent = moving;
                st.MovingDesired = desired;
                st.MovingPopulation = moving;
                MeasureTown(world, cs, out int mHouses, out int mTurrets, out int mGates, out int mResearch);
                st.Houses = mHouses;
                st.Turrets = mTurrets;
                st.Gates = mGates;
                st.Research = mResearch;
                // 玩家到镇（镇已加载）且已重刷：把非守卫城镇居民实际刷到 floor(人口)（人口不超过床位数）
                if (st.Respawned && st.Pop >= 1.0)
                {
                    int target = (int)Math.Floor(st.Pop);
                    int need = target - civilians;
                    if (need > 0)
                    {
                        PopulationSystem? popSys = world.SystemOf<PopulationSystem>();
                        if (popSys != null && TownLoaded(popSys, st.Site))
                        {
                            try
                            {
                                TopUpResidents(world, popSys, st, need);
                            }
                            catch (Exception e)
                            {
                                _log("top-up residents failed: " + e.Message);
                            }
                        }
                    }
                }
            }
            if (!st.Switched)
            {
                st.PopAt = now;
                if (st.Beds > 0)
                {
                    st.Pop = Math.Min(st.Beds, st.Pop);
                }
                continue;
            }
            double dt = now - st.PopAt;
            st.PopAt = now;
            if (dt <= 0.0 || dt > 720.0)
            {
                continue;
            }
            double popCapNow = st.Beds > 0 ? st.Beds : 0.0;
            st.Pop = Math.Min(popCapNow, st.Pop + dt / 24.0 * HouseLogic.PopPerDay(st.Tier));
        }
    }

    // 到镇补刷：每次最多补 2 队「城镇居民」小队（用缓存的居民模板副本/住处），下次统计再补到 floor(人口)
    private void TopUpResidents(World world, PopulationSystem pop, HouseTownState st, int need)
    {
        if (need <= 0 || string.IsNullOrEmpty(st.ResTplId) || string.IsNullOrEmpty(st.ResHomeKey))
        {
            return;
        }
        int s = st.Site;
        if (s < 0 || s >= _data.Sites.Count || !TownLoaded(pop, s))
        {
            return;
        }
        TownSite site = _data.Sites[s];
        GameRecord? variantRec = _data.Db.Find(HouseData.VariantIdFor(site.Record.Id));
        if (variantRec == null)
        {
            return;
        }
        TownData playerVersion = TownData.From(variantRec);
        TownData folkVersion = playerVersion with { Faction = HouseData.TownsfolkFactionId };
        _data.SetReplacement(s, folkVersion);
        try
        {
            for (int i = 0; i < 2 && need > 0; i++)
            {
                if (SpawnCachedFolkSquad(world, pop, st, site, st.ResTplId, st.ResHomeKey) == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            _data.SetReplacement(s, playerVersion);
        }
    }

    // 右键「对话」：直接以自定义事件号开始交谈（不经过事件 1，城镇居民不会被引擎标成“可对话”）
    private void TryStartTownsfolkTalk(World world, int talkerSlot, int talkerGen, int targetSlot, int targetGen)
    {
        if (DialogueStartMethod == null)
        {
            return;
        }
        CharacterTable chars = world.Characters;
        if (!chars.TryResolveNext(new CharacterId(talkerSlot, talkerGen), out int talker) ||
            !chars.TryResolveNext(new CharacterId(targetSlot, targetGen), out int target))
        {
            return;
        }
        CharacterCold? talkerCold = chars.Cold(talker);
        CharacterCold? targetCold = chars.Cold(target);
        int folk = _data.FactionIndex(HouseData.TownsfolkFactionId);
        if (talkerCold == null || targetCold == null || !talkerCold.IsPlayer || targetCold.IsPlayer || folk < 0 || targetCold.Faction != folk)
        {
            return;
        }
        Meitou.Simulation.Dialogue.DialogueSystem? dialogue = world.SystemOf<Meitou.Simulation.Dialogue.DialogueSystem>();
        if (dialogue == null)
        {
            return;
        }
        try
        {
            DialogueStartMethod.Invoke(dialogue, new object[]
            {
                world, chars.IdOf(target), chars.IdOf(talker), HouseData.TalkEvent, false, true, -1,
            });
        }
        catch (Exception e)
        {
            _log("townsfolk talk failed: " + e.Message);
        }
    }

    private bool _tickLogged;

    public void SlowWorld(World world)
    {
        _world = world;
        if (!_tickLogged)
        {
            _tickLogged = true;
            _log("house system ticking");
        }
        string? pending = _pendingDebug;
        if (pending != null)
        {
            _pendingDebug = null;
            try
            {
                _debugResult = DebugRun(world, pending);
            }
            catch (Exception e)
            {
                _debugResult = "debug error: " + e.Message;
            }
        }
        StepCapture(world);
        StepPrompt(world);
        StepSwitch(world);
        StepRespawn(world);
        StepTownDoors(world);
        StepPop(world);
        StepTax(world);
        StepCaravan(world);
    }

    private volatile List<HousePaySiteView> _paySites = new List<HousePaySiteView>();

    private int _doorTick;

    // 占领后的城镇切到了玩家派系：引擎对“玩家拥有的建筑”会拒绝 NPC 的开门/锁 doorstep 行为
    // （GateGoals.OpenRound 遇 OwnedByHuman 直接放弃；LockSystem.Advance 也会中止非房主派系的 lock/unlock 回合），
    // 而城门门记录是 always locks（一关就锁）→ 大门关上+上锁后没人再开；店门/房门也不会按 AI 日常开关。
    // 这里由 mod 兜底：城门保证“未锁 + 常开”，城镇居民住/开店的建筑保证门不被锁死，店铺门常开（近似原版白天开门）。
    private void StepTownDoors(World world)
    {
        if (++_doorTick < 15)
        {
            return;
        }
        _doorTick = 0;
        FixtureRegistry? fx = world.Fixtures;
        if (fx == null || _states.Count == 0)
        {
            return;
        }
        int folk = _data.FactionIndex(HouseData.TownsfolkFactionId);
        foreach (HouseTownState st in _states.Values)
        {
            if (!st.Switched || st.Site < 0 || st.Site >= _data.Sites.Count)
            {
                continue;
            }
            TownSite site = _data.Sites[st.Site];
            var siteKeys = new HashSet<string>(StringComparer.Ordinal);
            var keepOpen = new HashSet<string>(StringComparer.Ordinal);
            var keepUnlocked = new HashSet<string>(StringComparer.Ordinal);
            foreach (TownBuilding b in site.Buildings)
            {
                siteKeys.Add(b.Key);
                if (b.IsGate)
                {
                    keepOpen.Add(b.Key);
                    keepUnlocked.Add(b.Key);
                }
            }
            if (folk >= 0)
            {
                foreach (Squad sq in world.Squads.All)
                {
                    if (sq.Dead || sq.Faction != folk)
                    {
                        continue;
                    }
                    TownBuilding? home = sq.HomeBuilding;
                    if (home == null || !siteKeys.Contains(home.Key))
                    {
                        continue;
                    }
                    keepUnlocked.Add(home.Key);
                    if (sq.Shop != null)
                    {
                        keepOpen.Add(home.Key);
                    }
                }
            }
            foreach (TownBuilding b in site.Buildings)
            {
                bool open = keepOpen.Contains(b.Key);
                bool unlock = open || keepUnlocked.Contains(b.Key);
                if (!open && !unlock)
                {
                    continue;
                }
                foreach (Fixture f in fx.OfBuilding(b.Key))
                {
                    if (f.Kind != FixtureKind.Door)
                    {
                        continue;
                    }
                    LockState? lk = f.Lock;
                    if (unlock && lk != null && lk.Locked && !lk.IsBroken)
                    {
                        fx.SetLocked(f, false);
                    }
                    if (open && f.Motion == DoorMotion.Closed)
                    {
                        FixtureRegistry.OpenDoor(f);
                    }
                }
            }
        }
        StripSquatterFurniture(world);
    }

    private static readonly FieldInfo? NestCampsField = typeof(NestBuildings).GetField("_camps", BindingFlags.Instance | BindingFlags.NonPublic);

    // 已占领城镇里清掉 Reactive World 的「占屋者(Squatter)」营地家具（Squatter's Camp Bed/Campfire/Stool/Sitting spot）。
    // 这些是 RW 占屋者模板带 `nest` 引用、引擎 ResidentNests 按居民模板贴在建筑物里生成的营地物件（NestPiece）；
    // 城镇被我们切版本后旧营地不会被自动清掉，床还可能卡在别的家具里导致 NPC 反复“上床睡觉/急救”。这里直接摘除。
    private void StripSquatterFurniture(World world)
    {
        NestBuildings? nests = world.NestBuildings;
        if (nests == null || NestCampsField == null || NestCampsField.GetValue(nests) is not System.Collections.IDictionary camps)
        {
            return;
        }
        List<(int Key, object Camp)> snapshot = new List<(int, object)>();
        foreach (System.Collections.DictionaryEntry entry in camps)
        {
            if (entry.Key is int key && entry.Value != null)
            {
                snapshot.Add((key, entry.Value));
            }
        }
        foreach ((int campKey, object camp) in snapshot)
        {
            if (camp.GetType().GetProperty("Layout")?.GetValue(camp) is not NestLayout layout || layout.Pieces.Count == 0)
            {
                continue;
            }
            foreach (HouseTownState st in _states.Values)
            {
                if (!st.Switched || st.Site < 0 || st.Site >= _data.Sites.Count)
                {
                    continue;
                }
                TownSite site = _data.Sites[st.Site];
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (TownBuilding b in site.Buildings)
                {
                    keys.Add(b.Key);
                }
                float reach = site.Town.Radius + 500f;
                float reach2 = reach * reach;
                var removed = new List<NestPiece>();
                foreach (NestPiece p in layout.Pieces)
                {
                    if (!IsSquatterRecord(p.Record))
                    {
                        continue;
                    }
                    bool here = (p.Home != null && keys.Contains(p.Home)) ||
                        (p.Position.X - site.Position.X) * (p.Position.X - site.Position.X) + (p.Position.Z - site.Position.Z) * (p.Position.Z - site.Position.Z) <= reach2;
                    if (here)
                    {
                        removed.Add(p);
                    }
                }
                if (removed.Count == 0)
                {
                    continue;
                }
                world.Fixtures.UnregisterNestBuildings(world, removed);
                var removedIds = new HashSet<string>(removed.Select(p => p.Id), StringComparer.Ordinal);
                List<NestPiece> keep = layout.Pieces.Where(p => !removedIds.Contains(p.Id)).ToList();
                var newLayout = new NestLayout(keep, layout.Meshes, layout.Drops);
                int owner = camp.GetType().GetProperty("Owner")?.GetValue(camp) is int o ? o : _data.FactionOfSite(st.Site);
                Vector2 centre = camp.GetType().GetProperty("Centre")?.GetValue(camp) is Vector2 c ? c : new Vector2(site.Position.X, site.Position.Z);
                string record = camp.GetType().GetProperty("Record")?.GetValue(camp) as string ?? site.Town.Id;
                var furniture = camp.GetType().GetProperty("Furniture")?.GetValue(camp) as IReadOnlyDictionary<string, List<HomeSpot>>;
                nests.Set(campKey, newLayout, owner, centre, record, furniture);
                _log("removed squatter furniture: " + site.Town.Name + " count=" + removed.Count);
                break;
            }
        }
    }

    private bool IsSquatterRecord(string recordId)
    {
        if (string.IsNullOrEmpty(recordId))
        {
            return false;
        }
        if (_data.Db.Find(recordId)?.Name is string name && name.Contains("Squatter", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return recordId == "5025191-Reactive World.mod" || recordId == "5025192-Reactive World.mod"
            || recordId == "5025193-Reactive World.mod" || recordId == "5025194-Reactive World.mod";
    }

    // ---------------------------------------------------------------- 占领判定

    private void StepCapture(World world)
    {
        CharacterTable chars = world.Characters;
        int high = chars.HighWater;
        _playerSpots.Clear();
        for (int i = 0; i < high; i++)
        {
            if (!chars.Next[i].Alive)
            {
                continue;
            }
            CharacterCold? cold = chars.Cold(i);
            if (cold != null && cold.IsPlayer)
            {
                Vector3 p = chars.Next[i].Position;
                _playerSpots.Add(new Vector2(p.X, p.Z));
            }
        }
        if (_playerSpots.Count == 0)
        {
            return;
        }

        PopulationSystem? pop = world.SystemOf<PopulationSystem>();
        GameDatabase db = _data.Db;
        IReadOnlyList<TownSite> sites = _data.Sites;
        for (int s = 0; s < sites.Count; s++)
        {
            if (_states.ContainsKey(s))
            {
                continue;
            }
            TownSite site = sites[s];
            GameRecord? rec = db.Find(site.Record.Id);
            if (rec == null || !HouseData.IsCapturableTownRecord(db, rec))
            {
                continue;
            }
            int townFaction = _data.FactionOfSite(s);
            if (townFaction < 0 || _data.IsPlayerFaction(world, townFaction))
            {
                continue;
            }
            Vector2 centre = new Vector2(site.Position.X, site.Position.Z);
            if (!AnySpotWithin(_playerSpots, centre, site.Town.Radius + 600f))
            {
                _loadedTicks.Remove(s);
                _seenArmedVisit.Remove(s);
                continue;
            }
            // 只在城镇完全加载后判定：加载中/刚传送进来时守卫还没刷出来，避免误判为“全部死亡”
            if (pop == null || !TownLoaded(pop, s))
            {
                _loadedTicks.Remove(s);
                _seenArmedVisit.Remove(s);
                continue;
            }
            int ticks = _loadedTicks.GetValueOrDefault(s) + 1;
            _loadedTicks[s] = ticks;
            int armed = CountArmedAlive(world, chars, s, site, townFaction);
            if (armed > 0)
            {
                _seenArmed.Add(s);
                _seenArmedVisit.Add(s);
                continue;
            }
            // 本次进城见过守卫 → 立即判定；只在以前的访问里见过 → 需要本次加载稳定 10 秒后再判定
            if (!(_seenArmedVisit.Contains(s) || (_seenArmed.Contains(s) && ticks > 300)))
            {
                continue;
            }
            Capture(world, s, site, townFaction);
        }
    }

    private static bool AnySpotWithin(List<Vector2> spots, Vector2 centre, float range)
    {
        float r2 = range * range;
        for (int i = 0; i < spots.Count; i++)
        {
            float dx = spots[i].X - centre.X;
            float dz = spots[i].Y - centre.Y;
            if (dx * dx + dz * dz <= r2)
            {
                return true;
            }
        }
        return false;
    }

    private static int CountArmedAlive(World world, CharacterTable chars, int site, TownSite ts, int townFaction)
    {
        int high = chars.HighWater;
        Vector3 c = ts.Position;
        float radius = ts.Town.Radius * 1.5f;
        float r2 = radius * radius;
        int alive = 0;
        for (int i = 0; i < high; i++)
        {
            if (!chars.Next[i].Alive)
            {
                continue;
            }
            CharacterCold? cold = chars.Cold(i);
            if (cold == null || cold.IsPlayer || cold.Faction != townFaction)
            {
                continue;
            }
            if (cold.NpcClass != FundamentalType.LawEnforcement && cold.NpcClass != FundamentalType.Military)
            {
                continue;
            }
            bool belongs = false;
            Squad? squad = world.Squads.Find(cold.SquadId);
            if (squad != null && squad.Town == site)
            {
                belongs = true;
            }
            if (!belongs)
            {
                Vector3 p = chars.Next[i].Position;
                float dx = p.X - c.X;
                float dz = p.Z - c.Z;
                if (dx * dx + dz * dz > r2)
                {
                    continue;
                }
            }
            if (cold.IsImprisoned || cold.DiedTick >= 0)
            {
                continue;
            }
            MedicalState? med = cold.Medical;
            if (med != null && med.Dead)
            {
                continue;
            }
            alive++;
        }
        return alive;
    }

    private void Capture(World world, int siteIndex, TownSite site, int townFaction)
    {
        HouseTownState st = new HouseTownState
        {
            Site = siteIndex,
            Tier = 0,
            Kind = (byte)HouseLogic.KindOfTownType(site.Town.Type),
            Pop = 0,
            PopAt = world.GameHours,
            Name = site.Town.Name,
            OriginalFactionId = site.Record.Faction ?? "",
            CapturedAt = world.GameHours,
            LastTax = world.GameHours,
            TaxMode = 0,
            GoodsItem = "",
        };
        _states[siteIndex] = st;
        _seenArmed.Remove(siteIndex);
        _log("captured town: " + st.Name + " (site " + siteIndex + ", " + HouseLogic.KindName(st.Kind, st.Tier) + " " + HouseLogic.GradeOf(st.Tier) + "级)");
        try
        {
            world.Post("占领城镇：" + st.Name + "（" + HouseLogic.KindName(st.Kind, st.Tier) + " · 1级）。离开城镇后归入你的派系。");
        }
        catch
        {
        }
    }

    // ---------------------------------------------------------------- 版本切换

    private void StepSwitch(World world)
    {
        PopulationSystem? pop = world.SystemOf<PopulationSystem>();
        if (pop == null)
        {
            return;
        }
        foreach (HouseTownState st in _states.Values.ToList())
        {
            if (st.Switched || st.Site < 0 || st.Site >= _data.Sites.Count)
            {
                continue;
            }
            TownSite site = _data.Sites[st.Site];
            string variantId = HouseData.VariantIdFor(site.Record.Id);
            if (_data.Db.Find(variantId) == null)
            {
                st.Switched = true; // 没有变体记录（不该发生），避免死循环
                continue;
            }
            bool ok;
            try
            {
                ok = pop.ApplyTownVersion(world, st.Site, variantId, keepResidents: false);
            }
            catch (Exception e)
            {
                _log("ApplyTownVersion failed: " + e.Message);
                st.Switched = true;
                continue;
            }
            if (!ok)
            {
                continue; // 城镇还加载着，等卸载后再切
            }
            st.Switched = true;
            PatchBuildTowns(world, st.Site);
            _log("town switched to player faction: " + st.Name + " (site " + st.Site + ")");
        }
    }

    private void PatchBuildTowns(World world, int site)
    {
        ConstructionSystem? construction = world.SystemOf<ConstructionSystem>();
        if (construction == null || BuildTownsField == null)
        {
            return;
        }
        if (BuildTownsField.GetValue(construction) is not IList<PlacementTown> list || site < 0 || site >= list.Count)
        {
            return;
        }
        TownSite ts = _data.Sites[site];
        list[site] = new PlacementTown(ts.Town, new Vector2(ts.Position.X, ts.Position.Z));
    }

    // ---------------------------------------------------------------- 居民重刷

    private bool TownLoaded(PopulationSystem pop, int site)
    {
        if (TownLoadedMethod == null)
        {
            return false;
        }
        try
        {
            return TownLoadedMethod.Invoke(pop, new object[] { site }) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private void StepRespawn(World world)
    {
        PopulationSystem? pop = world.SystemOf<PopulationSystem>();
        if (pop == null)
        {
            return;
        }
        foreach (HouseTownState st in _states.Values.ToList())
        {
            if (!st.Switched || st.Respawned || st.Site < 0 || st.Site >= _data.Sites.Count)
            {
                continue;
            }
            if (!TownLoaded(pop, st.Site))
            {
                continue; // 玩家回到镇上（城镇重新加载）时再刷
            }
            try
            {
                RespawnTownsfolk(world, pop, st);
                st.Respawned = true;
            }
            catch (Exception e)
            {
                _log("respawn townsfolk failed: " + e.Message);
            }
        }
    }

    private void RespawnTownsfolk(World world, PopulationSystem pop, HouseTownState st)
    {
        int s = st.Site;
        TownSite site = _data.Sites[s];
        GameDatabase db = _data.Db;
        TownData orig = site.Record;
        FactionData? origFaction = null;
        if (orig.Faction != null)
        {
            int fi = _data.FactionIndex(orig.Faction);
            if (fi >= 0)
            {
                origFaction = _data.FactionRecord(fi);
            }
        }
        GameRecord? variantRec = db.Find(HouseData.VariantIdFor(orig.Id));
        if (variantRec == null)
        {
            return;
        }
        TownData playerVersion = TownData.From(variantRec);
        TownData folkVersion = playerVersion with { Faction = HouseData.TownsfolkFactionId };

        // 切到玩家派系后房屋 OwnerFactionId 都成了玩家派系，不能按“玩家派系建筑排除”来分配，否则一间房都配不到
        List<(TownBuilding Building, SquadTemplate Template)> housed = ResidentHomes.Assign(db, orig, origFaction, site.Buildings, null, null, null);

        var plans = new List<(TownBuilding Home, SquadTemplate Template, ulong Key)>();
        if (ResidentPlansMethod != null)
        {
            object? result = ResidentPlansMethod.Invoke(pop, new object[] { site, housed, world.Seed });
            if (result is IEnumerable en)
            {
                foreach (object o in en)
                {
                    if (o is ValueTuple<TownBuilding, SquadTemplate, ulong> t)
                    {
                        plans.Add(t);
                    }
                }
            }
        }
        List<RecordLink> bars = PopulationSystem.BarEntries(orig, origFaction);

        _data.SetReplacement(s, folkVersion);
        try
        {
            int spawned = 0;
            st.GuardTplId = "";
            st.ResTplId = "";
            st.GuardHomeKey = "";
            st.ResHomeKey = "";
            if (SpawnTownSquadMethod != null)
            {
                foreach (var plan in plans)
                {
                    SquadTemplate tplSource = plan.Template;
                    string usedTplId = plan.Template.Id;
                    GameRecord? copyRec = db.Find(HouseData.TemplateCopyIdFor(tplSource.Id));
                    if (copyRec != null && copyRec.Type == FcsRecordType.SquadTemplate)
                    {
                        tplSource = SquadTemplate.From(copyRec);
                        usedTplId = copyRec.StringId;
                    }
                    SquadTemplate tpl = tplSource with { Faction = HouseData.TownsfolkFactionId };
                    object? r = SpawnTownSquadMethod.Invoke(pop, new object?[] { world, site, tpl, plan.Home, CharacterSpawnKind.Town, true, null });
                    if (r != null)
                    {
                        spawned++;
                        Squad? sq = r as Squad;
                        RenameTownsfolkSquad(world, sq);
                        if (sq != null && sq.Name == "城镇守卫队" && st.GuardTplId.Length == 0)
                        {
                            st.GuardTplId = usedTplId;
                            st.GuardHomeKey = plan.Home.Key;
                        }
                        else if (sq != null && sq.Name == "城镇居民队" && st.ResTplId.Length == 0)
                        {
                            st.ResTplId = usedTplId;
                            st.ResHomeKey = plan.Home.Key;
                        }
                    }
                }
            }
            if (SpawnBarSquadMethod != null)
            {
                for (int i = 0; i < bars.Count; i++)
                {
                    RecordLink link = bars[i];
                    GameRecord? tr = db.Find(link.Id);
                    if (tr == null || !ResidentHomes.IsTemplate(tr))
                    {
                        continue;
                    }
                    ulong baseKey = Rng.Mix(0xBA45UL ^ ((ulong)s << 40) ^ ((ulong)i << 20) ^ 0xFFFFFUL);
                    int n = BarCount(link.V0, link.V1, world.Seed, baseKey);
                    for (int j = 0; j < n; j++)
                    {
                        ulong key = Rng.Mix(0xBA45UL ^ ((ulong)s << 40) ^ ((ulong)i << 20) ^ (ulong)j);
                        GameRecord useRec = db.Find(HouseData.TemplateCopyIdFor(tr.StringId)) ?? tr;
                        SquadTemplate tpl = SquadTemplate.From(useRec) with { Faction = HouseData.TownsfolkFactionId };
                        object? br = SpawnBarSquadMethod.Invoke(pop, new object?[] { world, site, tpl, key });
                        spawned++;
                        RenameTownsfolkSquad(world, br as Squad);
                    }
                }
            }
            // 等级越高防卫/人口越多：每高 1 档再多刷 1 队守卫 + 1 队居民
            for (int e = 0; e < st.Tier; e++)
            {
                spawned += SpawnCachedFolkSquad(world, pop, st, site, st.GuardTplId, st.GuardHomeKey);
                spawned += SpawnCachedFolkSquad(world, pop, st, site, st.ResTplId, st.ResHomeKey);
            }
            _log("townsfolk respawned: " + st.Name + " (site " + s + ", squads " + spawned + ", plans " + plans.Count + ")");
        }
        finally
        {
            _data.SetReplacement(s, playerVersion);
        }
    }

    // 重刷出来的城镇居民按职业改成中性名字（不再沿用“圣国哨兵”之类的原派系模板名）；独特角色保留原名
    private void RenameTownsfolkSquad(World world, Squad? squad)
    {
        if (squad == null || squad.Members.Count == 0)
        {
            return;
        }
        CharacterTable chars = world.Characters;
        int guards = 0, traders = 0, folk = 0;
        bool hasUnique = false;
        foreach (CharacterId member in squad.Members)
        {
            if (!chars.TryResolveNext(member, out int slot))
            {
                continue;
            }
            CharacterCold? cold = chars.Cold(slot);
            if (cold == null)
            {
                continue;
            }
            if (UniqueCharacters.IsUnique(_data.Db.Find(cold.RecordId)))
            {
                hasUnique = true;
                continue;
            }
            if (cold.NpcClass == FundamentalType.LawEnforcement || cold.NpcClass == FundamentalType.Military)
            {
                cold.Name = "城镇守卫";
                guards++;
            }
            else if (cold.NpcClass == FundamentalType.Trader)
            {
                cold.Name = "城镇商人";
                traders++;
            }
            else
            {
                cold.Name = "城镇居民";
                folk++;
            }
        }
        if (hasUnique)
        {
            return;
        }
        if (guards >= traders && guards >= folk && guards > 0)
        {
            squad.Name = "城镇守卫队";
        }
        else if (traders > folk && traders > 0)
        {
            squad.Name = "城镇商人队";
        }
        else
        {
            squad.Name = "城镇居民队";
        }
    }

    private static int BarCount(int v0, int v1, ulong seed, ulong key)
    {
        int num = (v0 > 2) ? (int)((double)v1 * 0.5 * 0.009999999776482582 * (double)v0) : 0;
        int num2 = 0;
        while (num < v0 && Rng.Int(Rng.Hash(seed, key, RngPurpose.Spawn, 77uL + (ulong)num2), 101) <= v1)
        {
            num++;
            num2++;
        }
        return num;
    }

    // ---------------------------------------------------------------- 税收

    private void StepTax(World world)
    {
        double now = world.GameHours;
        foreach (HouseTownState st in _states.Values)
        {
            if (st.LastTax <= 0.0 || st.LastTax > now)
            {
                st.LastTax = now;
                continue;
            }
            int guard = 0;
            while (now - st.LastTax >= TaxPeriodHours && guard++ < 8)
            {
                st.LastTax += TaxPeriodHours;
                if (st.TaxMode == 0)
                {
                    int money = HouseLogic.MoneyByTier(st.Kind, st.Tier);
                    if (money > 0)
                    {
                        world.Player.Money += money;
                    }
                }
                else if (!string.IsNullOrEmpty(st.GoodsItem) && st.Site >= 0 && st.Site < _data.Sites.Count)
                {
                    int per = HouseLogic.GoodsPerDayFor(_data.Db, _data.Sites[st.Site], st.GoodsItem, _machines);
                    if (per > 0)
                    {
                        st.PendingGoods[st.GoodsItem] = st.PendingGoods.GetValueOrDefault(st.GoodsItem) + per;
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- 破损聚落弹窗与修复

    private void StepPrompt(World world)
    {
        if (_playerSpots.Count == 0)
        {
            return;
        }
        if (_dismissed.Count > 0)
        {
            foreach (int ds in _dismissed.ToList())
            {
                if (ds >= 0 && ds < _data.Sites.Count && !InTownRadius(_data.Sites[ds], _playerSpots))
                {
                    _dismissed.Remove(ds);
                }
            }
        }
        if (_promptSite >= 0)
        {
            if (_states.ContainsKey(_promptSite) || _promptSite >= _data.Sites.Count || !InTownRadius(_data.Sites[_promptSite], _playerSpots))
            {
                _promptSite = -1;
            }
            return;
        }
        int best = -1;
        float bestD = float.MaxValue;
        IReadOnlyList<TownSite> sites = _data.Sites;
        for (int st = 0; st < sites.Count; st++)
        {
            if (_states.ContainsKey(st) || _dismissed.Contains(st))
            {
                continue;
            }
            TownSite site = sites[st];
            if (site.Town.Type != TownType.Ruins)
            {
                continue;
            }
            if (!InTownRadius(site, _playerSpots))
            {
                continue;
            }
            if (!IsRuinPromptCandidate(world, st, site))
            {
                continue;
            }
            float dx = site.Position.X - _playerSpots[0].X;
            float dz = site.Position.Z - _playerSpots[0].Y;
            float d2 = dx * dx + dz * dz;
            if (d2 < bestD)
            {
                bestD = d2;
                best = st;
            }
        }
        if (best >= 0)
        {
            _promptSite = best;
        }
    }

    private static bool InTownRadius(TownSite site, List<Vector2> spots)
    {
        Vector2 centre = new Vector2(site.Position.X, site.Position.Z);
        float r2 = site.Town.Radius * site.Town.Radius;
        for (int i = 0; i < spots.Count; i++)
        {
            float dx = spots[i].X - centre.X;
            float dz = spots[i].Y - centre.Y;
            if (dx * dx + dz * dz <= r2)
            {
                return true;
            }
        }
        return false;
    }

    private bool IsRuinPromptCandidate(World world, int siteIndex, TownSite site)
    {
        if (site.Town.Type != TownType.Ruins)
        {
            return false;
        }
        GameDatabase db = _data.Db;
        GameRecord? rec = db.Find(site.Record.Id);
        if (rec == null || rec.Type != FcsRecordType.Town)
        {
            return false;
        }
        if (db.Find(HouseData.VariantIdFor(site.Record.Id)) == null)
        {
            return false;
        }
        if (!IsTownLikeRuin(site))
        {
            return false;
        }
        int townFaction = _data.FactionOfSite(siteIndex);
        if (townFaction >= 0)
        {
            CharacterTable chars = world.Characters;
            if (CountArmedAlive(world, chars, siteIndex, site, townFaction) > 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsTownLikeRuin(TownSite site)
    {
        TownData rec = site.Record;
        switch (rec.Type)
        {
            case TownType.Outpost:
            case TownType.Town:
            case TownType.Village:
            case TownType.SlaveCamp:
            case TownType.Military:
            case TownType.Prison:
                return true;
            case TownType.Ruins:
            case TownType.PointOfInterest:
                break;
            default:
                return false;
        }
        int walls = 0, houses = 0;
        foreach (TownBuilding b in site.Buildings)
        {
            if (b.IsWall || b.Function == 20)
            {
                walls++;
            }
            else if (b.CanHouse || b.HasInterior)
            {
                houses++;
            }
        }
        if (walls > 0 || houses >= 3)
        {
            return true;
        }
        return NameHasTownWord(site.Town.Name) || NameHasTownWord(rec.Name ?? "");
    }

    private static bool NameHasTownWord(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        string[] cn = { "城镇", "村庄", "定居", "农场", "矿场", "镇", "村", "城", "营", "堡", "要塞" };
        for (int i = 0; i < cn.Length; i++)
        {
            if (name.Contains(cn[i], StringComparison.Ordinal))
            {
                return true;
            }
        }
        string lower = name.ToLowerInvariant();
        string[] en = { "town", "village", "farm", "mine", "settlement", "camp", "fort", "bastion", "outpost" };
        for (int i = 0; i < en.Length; i++)
        {
            if (lower.Contains(en[i], StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountRuinedBuildings(FixtureRegistry? fixtures, TownSite site)
    {
        if (fixtures == null)
        {
            return 0;
        }
        int count = 0;
        foreach (TownBuilding b in site.Buildings)
        {
            if (fixtures.IsDestroyed(b))
            {
                count++;
            }
        }
        return count;
    }

    private static string TypeLabel(TownType type)
    {
        return type switch
        {
            TownType.Town => "城镇",
            TownType.Village => "村庄",
            TownType.Outpost => "据点",
            TownType.Military => "军营",
            TownType.Prison => "监狱",
            TownType.SlaveCamp => "奴隶营",
            TownType.Ruins => "废墟",
            TownType.PointOfInterest => "废墟",
            _ => "聚落",
        };
    }

    private void RepairTownBuildings(World world, int site)
    {
        if (!_states.TryGetValue(site, out HouseTownState? st) || site < 0 || site >= _data.Sites.Count)
        {
            return;
        }
        FixtureRegistry? fixtures = world.Fixtures;
        if (fixtures == null)
        {
            return;
        }
        TownSite siteData = _data.Sites[site];
        var ruined = new List<TownBuilding>();
        foreach (TownBuilding b in siteData.Buildings)
        {
            if (fixtures.IsDestroyed(b))
            {
                ruined.Add(b);
            }
        }
        if (ruined.Count == 0)
        {
            return;
        }
        int cost = ruined.Count * RepairCostPerBuilding;
        if (world.Player.Money < cost)
        {
            try
            {
                world.Post("修复破损建筑需要 c." + cost + "，猫咪不足。");
            }
            catch
            {
            }
            return;
        }
        int repaired = 0;
        foreach (TownBuilding b in ruined)
        {
            try
            {
                if (fixtures.SetRuined(world, b.Key, false))
                {
                    repaired++;
                }
            }
            catch (Exception e)
            {
                _log("repair failed for " + b.Key + ": " + e.Message);
            }
        }
        // 按实际修复成功的数量扣费
        cost = repaired * RepairCostPerBuilding;
        world.Player.Money -= cost;
        // 等级由人口/升级体系决定（HouseLogic.Tier），修建筑不改等级
        _log("town repaired: " + st.Name + " (site " + site + ", repaired " + repaired + "/" + ruined.Count + ", cost " + cost + ")");
        try
        {
            world.Post("已修复 " + st.Name + " 的 " + repaired + " 栋破损建筑（花费 c." + cost + "）。");
        }
        catch
        {
        }
    }

    // ---------------------------------------------------------------- 收税队伍（商队送货物到收税箱）

    private void StepCaravan(World world)
    {
        double now = world.GameHours;
        foreach (HouseTownState st in _states.Values.ToList())
        {
            int s = st.Site;
            if (s < 0 || s >= _data.Sites.Count)
            {
                continue;
            }
            TownSite site = _data.Sites[s];
            if (!st.Switched || st.PendingGoods.Count == 0)
            {
                if (_caravans.ContainsKey(s))
                {
                    CancelCaravan(world, s, dismiss: true);
                }
                continue;
            }
            if (!_caravans.TryGetValue(s, out CaravanRun? run))
            {
                if (now < _nextCaravanAt.GetValueOrDefault(s, -1000.0))
                {
                    continue;
                }
                if (!PlayerInTown(site) || !FindTaxBox(world, site, out Vector3 boxPos, out string boxId))
                {
                    continue;
                }
                PopulationSystem? pop = world.SystemOf<PopulationSystem>();
                int folk = _data.FactionIndex(HouseData.TownsfolkFactionId);
                string? templateId = CaravanTemplateOf(site);
                if (pop == null || folk < 0 || templateId == null)
                {
                    continue;
                }
                float r = site.Town.Radius;
                Vector2 centre = new Vector2(site.Position.X, site.Position.Z);
                int pid = pop.SpawnPlatoon(world, folk, templateId, s, centre, r * 1.05f, r * 1.45f, 0L, 3);
                if (pid < 0)
                {
                    _nextCaravanAt[s] = now + 0.05;
                    continue;
                }
                _caravans[s] = new CaravanRun { PlatoonId = pid };
                _log("tax caravan spawned: " + st.Name + " platoon=" + pid + " template=" + templateId);
                continue;
            }
            if (run.SquadId < 0)
            {
                foreach (Squad sq in world.Squads.All)
                {
                    if (sq.PlatoonId == run.PlatoonId && !sq.Dead && sq.Members.Count > 0)
                    {
                        run.SquadId = sq.Id;
                        break;
                    }
                }
                if (run.SquadId < 0)
                {
                    if (++run.WaitTicks > 3000)
                    {
                        CancelCaravan(world, s, dismiss: true);
                    }
                    continue;
                }
                _log("tax caravan active: " + st.Name + " squad=" + run.SquadId);
            }
            Squad? squad = world.Squads.Find(run.SquadId);
            if (squad == null || squad.Dead || squad.Members.Count == 0)
            {
                CancelCaravan(world, s, dismiss: false);
                continue;
            }
            if (!FindTaxBox(world, site, out Vector3 box, out string boxSiteId))
            {
                CancelCaravan(world, s, dismiss: true);
                continue;
            }
            if (++run.ActiveTicks > 6000)
            {
                // 走了约 3 分钟还没送到（多半被地形/门挡住），放弃这一趟，稍后重试
                _log("tax caravan timed out: site=" + s + " squad=" + run.SquadId);
                CancelCaravan(world, s, dismiss: true);
                _nextCaravanAt[s] = now + 0.5;
                continue;
            }
            CharacterTable chars = world.Characters;
            bool allNear = true;
            int alive = 0;
            foreach (CharacterId member in squad.Members)
            {
                if (!chars.TryResolveNext(member, out int slot))
                {
                    continue;
                }
                ref CharacterHot hot = ref chars.Next[slot];
                if (!hot.Alive)
                {
                    continue;
                }
                CharacterCold? cold = chars.Cold(slot);
                if (cold == null)
                {
                    continue;
                }
                alive++;
                float dx = hot.Position.X - box.X;
                float dz = hot.Position.Z - box.Z;
                if (dx * dx + dz * dz > 70f * 70f)
                {
                    allNear = false;
                    RunningTask? running = cold.Running;
                    bool mine = running != null && running.Row == (TaskType)1100;
                    if (!mine)
                    {
                        TaskStart.Walk(world, slot, box, cold.RunSpeed, (TaskType)1100, TaskSource.Goal);
                    }
                }
            }
            if (alive == 0 || !allNear)
            {
                continue;
            }
            // 到箱边：把待配送货物逐个放进镇内所有收税箱（放不下的留给下一趟）
            int delivered = 0;
            bool anyStorage = false;
            var storages = new List<Inventory>();
            foreach ((string boxId, Vector3 _) in CollectTaxBoxes(world, site))
            {
                Inventory? stg = TaxBoxStorage(world, boxId);
                if (stg != null)
                {
                    storages.Add(stg);
                    anyStorage = true;
                }
            }
            if (!anyStorage)
            {
                _log("tax caravan: tax box storage missing for " + st.Name);
                CancelCaravan(world, s, dismiss: true);
                continue;
            }
            var keys = new List<string>(st.PendingGoods.Keys);
            foreach (string key in keys)
            {
                int left = st.PendingGoods[key];
                foreach (Inventory stg in storages)
                {
                    while (left > 0)
                    {
                        ItemInstance? one = _data.Items.Create(key, 1);
                        if (one == null || !stg.Add(one))
                        {
                            break;
                        }
                        left--;
                        delivered++;
                    }
                    if (left <= 0)
                    {
                        break;
                    }
                }
                if (left <= 0)
                {
                    st.PendingGoods.Remove(key);
                }
                else
                {
                    st.PendingGoods[key] = left;
                }
            }
            _log("tax caravan delivered: " + st.Name + " items=" + delivered + " left=" + st.PendingGoods.Count);
            CancelCaravan(world, s, dismiss: true);
            _nextCaravanAt[s] = now + 4.0;
        }
    }

    private void CancelCaravan(World world, int site, bool dismiss)
    {
        if (!_caravans.TryGetValue(site, out CaravanRun? run))
        {
            return;
        }
        _caravans.Remove(site);
        _log("tax caravan cancelled: site=" + site + " platoon=" + run.PlatoonId + " squad=" + run.SquadId + " dismiss=" + dismiss);
        if (dismiss)
        {
            try
            {
                world.SystemOf<PopulationSystem>()?.DespawnPlatoon(world, run.PlatoonId);
            }
            catch
            {
            }
        }
    }

    private bool PlayerInTown(TownSite site)
    {
        Vector2 centre = new Vector2(site.Position.X, site.Position.Z);
        float r = site.Town.Radius;
        float r2 = r * r;
        for (int i = 0; i < _playerSpots.Count; i++)
        {
            float dx = _playerSpots[i].X - centre.X;
            float dz = _playerSpots[i].Y - centre.Y;
            if (dx * dx + dz * dz <= r2)
            {
                return true;
            }
        }
        return false;
    }

    private List<(string Id, Vector3 Pos)> CollectTaxBoxes(World world, TownSite site)
    {
        var found = new List<(float D2, string Id, Vector3 Pos)>();
        Vector3 c = site.Position;
        float r2 = site.Town.Radius * site.Town.Radius;
        foreach (BuildSite bs in world.Buildings.All)
        {
            if (bs.Record != HouseData.TaxBoxRecordId || bs.Owner != _data.PlayerFaction || !bs.Complete || bs.Destroyed)
            {
                continue;
            }
            Vector3 p = bs.Position;
            float dx = p.X - c.X;
            float dz = p.Z - c.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 <= r2)
            {
                found.Add((d2, bs.Id, p));
            }
        }
        found.Sort((a, b) => a.D2.CompareTo(b.D2));
        var result = new List<(string, Vector3)>(found.Count);
        foreach (var f in found)
        {
            result.Add((f.Id, f.Pos));
        }
        return result;
    }

    private bool FindTaxBox(World world, TownSite site, out Vector3 position, out string buildId)
    {
        position = default;
        buildId = "";
        List<(string Id, Vector3 Pos)> boxes = CollectTaxBoxes(world, site);
        if (boxes.Count == 0)
        {
            return false;
        }
        buildId = boxes[0].Id;
        position = boxes[0].Pos;
        return true;
    }

    private Inventory? TaxBoxStorage(World world, string buildId)
    {
        Machine? machine = world.Machines.Find(buildId);
        if (machine == null)
        {
            BuildSite? bs = world.Buildings.Find(buildId);
            ProductionSystem? prod = world.SystemOf<ProductionSystem>();
            if (bs != null && prod != null)
            {
                machine = prod.Ensure(world, bs);
            }
        }
        return machine?.Storage;
    }

    private string? CaravanTemplateOf(TownSite site)
    {
        TownData orig = site.Record;
        FactionData? origFaction = null;
        if (orig.Faction != null)
        {
            int fi = _data.FactionIndex(orig.Faction);
            if (fi >= 0)
            {
                origFaction = _data.FactionRecord(fi);
            }
        }
        foreach (RecordLink link in ResidentHomes.Entries(orig, origFaction))
        {
            GameRecord? rec = _data.Db.Find(link.Id);
            if (rec != null && ResidentHomes.IsTemplate(rec))
            {
                string copyId = HouseData.TemplateCopyIdFor(link.Id);
                return _data.Db.Find(copyId) != null ? copyId : link.Id;
            }
        }
        foreach (RecordLink link in PopulationSystem.BarEntries(orig, origFaction))
        {
            GameRecord? rec = _data.Db.Find(link.Id);
            if (rec != null && ResidentHomes.IsTemplate(rec))
            {
                string copyId = HouseData.TemplateCopyIdFor(link.Id);
                return _data.Db.Find(copyId) != null ? copyId : link.Id;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- 快照

    public object? Publish(World world)
    {
        FixtureRegistry? fixtures = world.Fixtures;
        List<HouseTownState> states = _states.Values.ToList();
        states.Sort((a, b) => a.Site.CompareTo(b.Site));
        var parents = new Dictionary<int, int>();
        foreach (HouseTownState st in states)
        {
            int parent = -1;
            if (st.ManualParent >= 0 && st.ManualParent != st.Site && _states.ContainsKey(st.ManualParent))
            {
                parent = st.ManualParent;
            }
            else if (st.ManualParent == -1)
            {
                parent = AutoParent(st, states);
            }
            parents[st.Site] = parent;
        }
        double now = world.GameHours;
        var list = new List<HouseTownView>(states.Count);
        foreach (HouseTownState st in states)
        {
            if (st.Site < 0 || st.Site >= _data.Sites.Count)
            {
                continue;
            }
            TownSite site = _data.Sites[st.Site];
            List<HouseGoodView> goods = HouseLogic.GoodsOf(_data.Db, site, _machines);
            var pending = new List<(string, int)>();
            int pendingTotal = 0;
            foreach (var kv in st.PendingGoods)
            {
                if (kv.Value > 0)
                {
                    pending.Add((kv.Key, kv.Value));
                    pendingTotal += kv.Value;
                }
            }
            int ruined = CountRuinedBuildings(fixtures, site);
            int popCap = st.Beds;
            int reqPop = HouseLogic.UpgradePopReq(st.Kind, st.Tier);
            int upgradeCost = HouseLogic.UpgradeCost(st.Tier);
            string ownerFactionName = st.Switched ? FactionNameOf(HouseData.PlayerFactionId) : FactionNameOf(st.OriginalFactionId);
            list.Add(new HouseTownView(
                st.Site,
                st.Name,
                st.Tier,
                st.Kind,
                st.Pop,
                popCap,
                reqPop,
                upgradeCost,
                ownerFactionName,
                st.ActualResidents,
                st.MovingCurrent,
                st.MovingDesired,
                st.MovingPopulation,
                st.Houses,
                st.Turrets,
                st.Gates,
                st.Research,
                FactionNameOf(st.OriginalFactionId),
                st.OriginalFactionId,
                site.Position.X,
                site.Position.Z,
                parents[st.Site],
                st.ManualParent,
                st.TaxMode,
                st.GoodsItem,
                HouseLogic.MoneyByTier(st.Kind, st.Tier),
                Math.Max(0.0, st.LastTax + TaxPeriodHours - now),
                st.Switched,
                st.Respawned,
                goods,
                pending,
                pendingTotal,
                ruined,
                ruined * RepairCostPerBuilding));
        }
        HousePromptView? prompt = null;
        if (_promptSite >= 0 && _promptSite < _data.Sites.Count && !_states.ContainsKey(_promptSite))
        {
            TownSite psite = _data.Sites[_promptSite];
            int pruined = CountRuinedBuildings(fixtures, psite);
            prompt = new HousePromptView(_promptSite, psite.Town.Name, TypeLabel(psite.Town.Type), pruined, pruined * RepairCostPerBuilding);
        }
        return new HousePanelState(list, prompt, _data.FactionIndex(HouseData.TownsfolkFactionId), _paySites);
    }

    private int AutoParent(HouseTownState st, List<HouseTownState> all)
    {
        // 最近且等级更高的已占领城镇，距离在 AutoAttachRange 内
        float best = HouseLogic.AutoAttachRange * HouseLogic.AutoAttachRange;
        int parent = -1;
        Vector3 a = _data.Sites[st.Site].Position;
        foreach (HouseTownState other in all)
        {
            if (other.Site == st.Site || other.Tier <= st.Tier)
            {
                continue;
            }
            Vector3 b = _data.Sites[other.Site].Position;
            float dx = b.X - a.X;
            float dz = b.Z - a.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 < best)
            {
                best = d2;
                parent = other.Site;
            }
        }
        return parent;
    }

    private string FactionNameOf(string factionId)
    {
        if (string.IsNullOrEmpty(factionId))
        {
            return "";
        }
        int idx = _data.FactionIndex(factionId);
        if (idx >= 0 && idx < _data.Factions.Count)
        {
            return _data.FactionRecord(idx).Name;
        }
        return factionId;
    }

    // ---------------------------------------------------------------- 调试

    private string DebugRun(World world, string verb)
    {
        var sb = new StringBuilder();
        if (verb.StartsWith("upgrade:", StringComparison.Ordinal))
        {
            if (_enqueue != null && int.TryParse(verb.Substring(8), out int ugSite))
            {
                _enqueue(new HouseUpgradeCommand(ugSite) { Tick = world.Tick });
                return "upgrade enqueued: " + ugSite;
            }
            return "usage: dbg upgrade:<site>";
        }
        if (verb.StartsWith("pop:", StringComparison.Ordinal))
        {
            string[] pparts = verb.Split(':');
            if (pparts.Length >= 3 && int.TryParse(pparts[1], out int ppSite) && _states.TryGetValue(ppSite, out HouseTownState? ppst))
            {
                if (pparts[2] == "max")
                {
                    ppst.Pop = ppst.Beds;
                }
                else if (double.TryParse(pparts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ppVal))
                {
                    ppst.Pop = ppVal;
                }
                else
                {
                    return "usage: dbg pop:<site>:<value|max>";
                }
                return "pop set: site=" + ppSite + " pop=" + ppst.Pop.ToString("0") + "/" + ppst.Beds + " req=" + HouseLogic.UpgradePopReq(ppst.Kind, ppst.Tier);
            }
            return "usage: dbg pop:<site>:<value|max>";
        }
        if (verb.StartsWith("tax:", StringComparison.Ordinal))
        {
            string[] parts = verb.Split(':');
            if (parts.Length >= 3 && int.TryParse(parts[1], out int txSite) && _states.TryGetValue(txSite, out HouseTownState? tst))
            {
                tst.TaxMode = parts[2] == "goods" ? (byte)1 : (byte)0;
                tst.GoodsItem = parts.Length > 3 ? parts[3] : "";
                sb.Append("tax set: site=" + txSite + " mode=" + tst.TaxMode + " item=" + tst.GoodsItem);
                return sb.ToString();
            }
            return "usage: dbg tax:<site>:money|goods[:<itemId>]";
        }
        if (verb.StartsWith("attach:", StringComparison.Ordinal))
        {
            string[] parts = verb.Split(':');
            if (parts.Length >= 3 && int.TryParse(parts[1], out int asite) && int.TryParse(parts[2], out int aparent) && _states.TryGetValue(asite, out HouseTownState? ast))
            {
                ast.ManualParent = aparent;
                sb.Append("attach set: site=" + asite + " parent=" + aparent);
                return sb.ToString();
            }
            return "usage: dbg attach:<site>:<parent>";
        }
        if (verb == "caravan")
        {
            foreach (var kv in _caravans)
            {
                CaravanRun cr = kv.Value;
                Squad? csq = cr.SquadId >= 0 ? world.Squads.Find(cr.SquadId) : null;
                sb.Append("caravan site=" + kv.Key + " platoon=" + cr.PlatoonId + " squad=" + cr.SquadId + " wait=" + cr.WaitTicks);
                CharacterTable ch3 = world.Characters;
                if (csq != null)
                {
                    sb.Append(" members=" + csq.Members.Count + " town=" + csq.Town + " faction=" + csq.Faction);
                    foreach (CharacterId m in csq.Members)
                    {
                        if (ch3.TryResolveNext(m, out int mslot))
                        {
                            CharacterCold? mc = ch3.Cold(mslot);
                            sb.Append(" [pos=" + ch3.Next[mslot].Position.X.ToString("0") + "," + ch3.Next[mslot].Position.Z.ToString("0") + " task=" + ch3.Next[mslot].Task + " row=" + (mc?.Running?.Row.ToString() ?? "-") + "]");
                        }
                    }
                }
                sb.Append("\n");
            }
            if (sb.Length == 0) sb.Append("no caravans");
            return sb.ToString();
        }
        if (verb == "prompt")
        {
            sb.Append("promptSite=" + _promptSite + " dismissed=" + _dismissed.Count);
            if (_promptSite >= 0 && _promptSite < _data.Sites.Count)
            {
                TownSite ps = _data.Sites[_promptSite];
                sb.Append(" name=" + ps.Town.Name + " type=" + ps.Town.Type + " ruined=" + CountRuinedBuildings(world.Fixtures, ps) + " inRadius=" + InTownRadius(ps, _playerSpots) + " candidate=" + IsRuinPromptCandidate(world, _promptSite, ps));
            }
            return sb.ToString();
        }
        if (verb.StartsWith("occupy:", StringComparison.Ordinal))
        {
            if (_enqueue != null && int.TryParse(verb.Substring(7), out int ocSite))
            {
                _enqueue(new HouseOccupyCommand(ocSite) { Tick = world.Tick });
                return "occupy enqueued: " + ocSite;
            }
            return "usage: dbg occupy:<site>";
        }
        if (verb.StartsWith("decline:", StringComparison.Ordinal))
        {
            if (_enqueue != null && int.TryParse(verb.Substring(8), out int dcSite))
            {
                _enqueue(new HouseDeclineCommand(dcSite) { Tick = world.Tick });
                return "decline enqueued: " + dcSite;
            }
            return "usage: dbg decline:<site>";
        }
        if (verb.StartsWith("repair:", StringComparison.Ordinal))
        {
            if (_enqueue != null && int.TryParse(verb.Substring(7), out int rpSite))
            {
                _enqueue(new HouseRepairCommand(rpSite) { Tick = world.Tick });
                return "repair enqueued: " + rpSite;
            }
            return "usage: dbg repair:<site>";
        }
        if (verb == "ruins")
        {
            Vector3 me0 = default;
            bool found0 = false;
            CharacterTable ch0 = world.Characters;
            for (int i = 0; i < ch0.HighWater && !found0; i++)
            {
                if (!ch0.Next[i].Alive) continue;
                CharacterCold? c0 = ch0.Cold(i);
                if (c0 != null && c0.IsPlayer) { me0 = ch0.Next[i].Position; found0 = true; }
            }
            var rows = new List<(float D2, string Line)>();
            for (int si = 0; si < _data.Sites.Count; si++)
            {
                TownSite sSite = _data.Sites[si];
                if (sSite.Town.Type != TownType.Ruins) continue;
                bool like = IsTownLikeRuin(sSite);
                bool variant = _data.Db.Find(HouseData.VariantIdFor(sSite.Record.Id)) != null;
                float dx = sSite.Position.X - me0.X, dz = sSite.Position.Z - me0.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 > 120000f * 120000f) continue;
                bool cand = found0 && IsRuinPromptCandidate(world, si, sSite);
                int ruined = CountRuinedBuildings(world.Fixtures, sSite);
                string line = "site=" + si + " " + sSite.Town.Name + " rec=" + sSite.Record.Id + " townlike=" + like + " variant=" + variant + " cand=" + cand + " ruined=" + ruined + " buildings=" + sSite.Buildings.Count + " at=" + sSite.Position.X.ToString("0") + "," + sSite.Position.Z.ToString("0") + " dist=" + MathF.Sqrt(d2).ToString("0");
                rows.Add((d2, line));
            }
            rows.Sort((a, b) => a.D2.CompareTo(b.D2));
            int lim = Math.Min(24, rows.Count);
            for (int i = 0; i < lim; i++) sb.Append("ruin " + rows[i].Line + "\n");
            if (rows.Count == 0) sb.Append("no ruins within 12km");
            return sb.ToString();
        }
        if (verb.StartsWith("dump:", StringComparison.Ordinal))
        {
            string did = verb.Substring(5);
            GameRecord? dr = _data.Db.Find(did);
            if (dr == null)
            {
                return "no record " + did;
            }
            sb.Append("== " + did + " " + dr.Type + " name=" + dr.Name);
            sb.Append("\n  bools: " + string.Join(", ", dr.Bools.Select(kv => kv.Key + "=" + kv.Value)));
            sb.Append("\n  ints: " + string.Join(", ", dr.Ints.Select(kv => kv.Key + "=" + kv.Value)));
            sb.Append("\n  floats: " + string.Join(", ", dr.Floats.Select(kv => kv.Key + "=" + kv.Value)));
            sb.Append("\n  strings: " + string.Join(", ", dr.Strings.Select(kv => kv.Key + "=" + kv.Value)));
            System.Reflection.FieldInfo? rf = typeof(GameRecord).GetField("_references", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            object? refs = rf?.GetValue(dr);
            if (refs is System.Collections.IEnumerable en)
            {
                foreach (object entry in en)
                {
                    Type et = entry.GetType();
                    object? k = et.GetProperty("Key")?.GetValue(entry);
                    object? v = et.GetProperty("Value")?.GetValue(entry);
                    if (k == null || v == null) continue;
                    var parts = new List<string>();
                    if (v is System.Collections.IEnumerable ven)
                    {
                        foreach (object rv in ven)
                        {
                            if (rv is GameReference gr) parts.Add(gr.TargetStringId + "(" + gr.Values.Value0 + "," + gr.Values.Value1 + "," + gr.Values.Value2 + ")");
                            else parts.Add(rv.ToString() ?? "?");
                        }
                    }
                    sb.Append("\n  ref[" + k + "]: " + string.Join(" ; ", parts));
                }
            }
            return sb.ToString();
        }
        if (verb.StartsWith("dlgscan:", StringComparison.Ordinal))
        {
            int ev = -1;
            int.TryParse(verb.Substring(8), out ev);
            int n = 0;
            foreach (GameRecord pkg in _data.Db.OfType(FcsRecordType.DialoguePackage))
            {
                foreach (GameReference gr in pkg.GetReferences("dialogs"))
                {
                    if (gr.Values.Value0 == ev || gr.Values.Value1 == ev || gr.Values.Value2 == ev)
                    {
                        sb.Append("pkg " + pkg.StringId + " [" + pkg.Name + "] -> " + gr.TargetStringId + "\n");
                        if (++n >= 14) return sb.ToString();
                    }
                }
            }
            if (sb.Length == 0) sb.Append("no package for event " + ev);
            return sb.ToString();
        }
        if (verb.StartsWith("tplcheck", StringComparison.Ordinal))
        {
            // 检查居民/酒吧模板里有哪些角色的角色记录带 dialogue 引用
            int tplCount = 0, charWithDlg = 0;
            foreach (GameRecord r in _data.Db.OfType(FcsRecordType.SquadTemplate))
            {
                tplCount++;
                foreach (string listName in new[] { "leader", "squad", "squad2", "choose from" })
                {
                    foreach (GameReference gr in r.GetReferences(listName))
                    {
                        GameRecord? cr = _data.Db.Find(gr.TargetStringId);
                        if (cr != null && cr.Type == FcsRecordType.Character && (cr.ReferenceCount("dialogue") > 0 || cr.ReferenceCount("dialogue package") > 0))
                        {
                            charWithDlg++;
                        }
                    }
                }
            }
            sb.Append("templates=" + tplCount + " charRefsWithDialogue=" + charWithDlg);
            return sb.ToString();
        }
        if (verb.StartsWith("bark:", StringComparison.Ordinal))
        {
            string[] bparts = verb.Substring(5).Split('.', ':');
            if (bparts.Length == 3 && int.TryParse(bparts[0], out int bSlot) && int.TryParse(bparts[1], out int bGen) && int.TryParse(bparts[2], out int bEv) && DialogueSayMethod != null)
            {
                CharacterTable ctb = world.Characters;
                if (!ctb.TryResolveNext(new CharacterId(bSlot, bGen), out int npcSlot))
                {
                    return "no such character";
                }
                Meitou.Simulation.Dialogue.DialogueSystem? dsb = world.SystemOf<Meitou.Simulation.Dialogue.DialogueSystem>();
                if (dsb == null)
                {
                    return "no dialogue system";
                }
                int playerSlot = -1;
                for (int i = 0; i < ctb.HighWater && playerSlot < 0; i++)
                {
                    if (!ctb.Next[i].Alive) continue;
                    CharacterCold? cc = ctb.Cold(i);
                    if (cc != null && cc.IsPlayer) playerSlot = i;
                }
                if (playerSlot < 0)
                {
                    return "no player character";
                }
                int roots = -1;
                if (DialogueSetOfMethod != null && DialogueSetOfMethod.Invoke(dsb, new object[] { world, npcSlot }) is Meitou.Data.Gameplay.Dialogue.DialogueSet setb)
                {
                    roots = setb.For(bEv).Count;
                }
                object? br = DialogueSayMethod.Invoke(dsb, new object[] { world, npcSlot, playerSlot, bEv });
                return "bark " + bSlot + "." + bGen + " ev=" + bEv + " roots=" + roots + " fired=" + br;
            }
            return "usage: dbg bark:<slot>.<gen>:<event>";
        }
        if (verb.StartsWith("camp:", StringComparison.Ordinal))
        {
            if (int.TryParse(verb.Substring(5), out int cSite) && cSite >= 0 && cSite < _data.Sites.Count)
            {
                NestBuildings? nb = world.NestBuildings;
                int campKey = NestBuildings.TownCamp(cSite);
                IReadOnlyList<NestPiece> pieces = nb != null ? nb.Of(campKey) : Array.Empty<NestPiece>();
                sb.Append("camp " + cSite + " key=" + campKey + " record=" + (nb?.RecordOf(campKey) ?? "-") + " pieces=" + pieces.Count + "\n");
                foreach (NestPiece p in pieces)
                {
                    GameRecord? pr = _data.Db.Find(p.Record);
                    sb.Append("  piece " + p.Id + " rec=" + p.Record + " name=" + (pr?.Name ?? "?") + " home=" + (p.Home ?? "-") + " pos=" + p.Position.X.ToString("0") + "," + p.Position.Z.ToString("0") + "\n");
                }
                return sb.ToString();
            }
            return "usage: dbg camp:<site>";
        }
        if (verb.StartsWith("fakedsq:", StringComparison.Ordinal))
        {
            // 测试用：在城镇营地(TownCamp)里塞一个 Squatter's Camp Bed 的 NestPiece + 注册 fixture，用 camp: 观察 StripSquatterFurniture 是否清掉它
            if (int.TryParse(verb.Substring(8), out int fSite) && fSite >= 0 && fSite < _data.Sites.Count)
            {
                TownSite fs = _data.Sites[fSite];
                int campKey = NestBuildings.TownCamp(fSite);
                int fowner = _data.FactionOfSite(fSite);
                Vector3 fpos = new Vector3(fs.Position.X + 120f, fs.Position.Y, fs.Position.Z + 120f);
                var piece = new NestPiece("sqtest-" + fSite, "5025192-Reactive World.mod", fpos, Quaternion.Identity);
                var list = new List<NestPiece>(world.NestBuildings.Of(campKey)) { piece };
                world.NestBuildings.Set(campKey, new NestLayout(list, new List<NestMesh>(), new List<NestDrop>()), fowner, new Vector2(fs.Position.X, fs.Position.Z), fs.Town.Id, null);
                world.Fixtures.RegisterNestBuilding(world, _data, piece, fowner, fSite, campKey);
                return "fake squatter piece added: " + piece.Id + " at " + fpos.X.ToString("0") + "," + fpos.Z.ToString("0");
            }
            return "usage: dbg fakedsq:<site>";
        }
        if (verb.StartsWith("tbf:", StringComparison.Ordinal))
        {
            if (int.TryParse(verb.Substring(4), out int tbfs) && tbfs >= 0 && tbfs < _data.Sites.Count)
            {
                TownSite s0 = _data.Sites[tbfs];
                foreach (TownBuilding b0 in s0.Buildings)
                {
                    if (b0.Fixtures.Count == 0)
                    {
                        continue;
                    }
                    sb.Append("b " + b0.Key + " " + b0.Name + " at=" + b0.Position.X.ToString("0") + "," + b0.Position.Z.ToString("0") + " fixtures=" + b0.Fixtures.Count + "\n");
                    foreach (TownFixture fx0 in b0.Fixtures)
                    {
                        GameRecord? fr = _data.Db.Find(fx0.RecordId);
                        sb.Append("   fx " + fx0.Id + " rec=" + fx0.RecordId + " name=" + (fr?.Name ?? "?") + " pos=" + fx0.Position.X.ToString("0") + "," + fx0.Position.Y.ToString("0") + "," + fx0.Position.Z.ToString("0") + " floor=" + fx0.Floor + "\n");
                    }
                }
                return sb.ToString();
            }
            return "usage: dbg tbf:<site>";
        }
        if (verb.StartsWith("tb:", StringComparison.Ordinal))
        {
            if (int.TryParse(verb.Substring(3), out int tbs) && tbs >= 0 && tbs < _data.Sites.Count)
            {
                TownSite s0 = _data.Sites[tbs];
                sb.Append("tb site=" + tbs + " " + s0.Town.Name + " type=" + s0.Town.Type + " buildings=" + s0.Buildings.Count + "\n");
                foreach (TownBuilding b0 in s0.Buildings)
                {
                    int bedCount = 0;
                    foreach (HomeSpot sp0 in b0.Spots)
                    {
                        if (sp0.Kind == HomeSpotKind.Bed)
                        {
                            bedCount++;
                        }
                    }
                    sb.Append("  b key=" + b0.Key + " id=" + b0.BuildingId + " name=" + b0.Name
                        + " at=" + b0.Position.X.ToString("0") + "," + b0.Position.Y.ToString("0") + "," + b0.Position.Z.ToString("0")
                        + " wall=" + b0.IsWall + " gate=" + b0.IsGate + " interior=" + b0.HasInterior + " canHouse=" + b0.CanHouse
                        + " destroyed=" + b0.Destroyed + " ruinedByRes=" + b0.RuinedByResidents
                        + " spots=" + b0.Spots.Count + "(bed " + bedCount + ") fixtures=" + b0.Fixtures.Count + " res=" + b0.ResidentsTemplate + "\n");
                }
                return sb.ToString();
            }
            return "usage: dbg tb:<site>";
        }
        if (verb.StartsWith("talk:", StringComparison.Ordinal))
        {
            string[] tparts = verb.Substring(5).Split('.');
            if (tparts.Length == 2 && int.TryParse(tparts[0], out int tSlot) && int.TryParse(tparts[1], out int tGen) && _enqueue != null)
            {
                CharacterTable ct0 = world.Characters;
                for (int i = 0; i < ct0.HighWater; i++)
                {
                    if (!ct0.Next[i].Alive) continue;
                    CharacterCold? cc0 = ct0.Cold(i);
                    if (cc0 != null && cc0.IsPlayer)
                    {
                        CharacterId tid = ct0.IdOf(i);
                        _enqueue(new HouseTalkCommand(tid.Slot, tid.Generation, tSlot, tGen) { Tick = world.Tick });
                        return "talk enqueued: " + tid + " -> " + tSlot + "." + tGen;
                    }
                }
                return "no player character";
            }
            return "usage: dbg talk:<slot>.<gen>";
        }
        if (verb == "dlgnear")
        {
            CharacterTable ch6 = world.Characters;
            Vector3 me6 = default;
            bool found6 = false;
            for (int i = 0; i < ch6.HighWater && !found6; i++)
            {
                if (!ch6.Next[i].Alive) continue;
                CharacterCold? c6 = ch6.Cold(i);
                if (c6 != null && c6.IsPlayer) { me6 = ch6.Next[i].Position; found6 = true; }
            }
            int folkIdx = _data.FactionIndex(HouseData.TownsfolkFactionId);
            Meitou.Simulation.Dialogue.DialogueSystem? ds = world.SystemOf<Meitou.Simulation.Dialogue.DialogueSystem>();
            int shown = 0;
            for (int i = 0; i < ch6.HighWater && shown < 6; i++)
            {
                if (!ch6.Next[i].Alive) continue;
                CharacterCold? c6 = ch6.Cold(i);
                if (c6 == null || c6.Faction != folkIdx) continue;
                float dx = ch6.Next[i].Position.X - me6.X, dz = ch6.Next[i].Position.Z - me6.Z;
                if (dx * dx + dz * dz > 400f * 400f) continue;
                Squad? sq6 = world.Squads.Find(c6.SquadId);
                sb.Append("dlgnear char=" + c6.Name + " record=" + c6.RecordId + " squadTpl=" + (sq6?.TemplateId ?? "-") + " sight=" + (ds != null && ds.HasSightLines(world, i)) + " trades=" + (ds != null && ds.Trades(world, i)) + " canTalk=" + world.CanTalk(ch6.IdOf(i)) + "\n");
                shown++;
            }
            if (shown == 0) sb.Append("no townsfolk near player");
            return sb.ToString();
        }
        if (verb == "taxbox")
        {
            GameRecord? boxRec = _data.Db.Find(HouseData.TaxBoxRecordId);
            sb.Append("record=" + (boxRec != null ? boxRec.Name + " type=" + boxRec.Type + " category=" + boxRec.GetString("building category") : "MISSING"));
            GameRecord? res = _data.Db.Find("1886-gamedata.base");
            bool hasRef = res != null && res.GetReferences("enable buildings").Any(x => x.TargetStringId == HouseData.TaxBoxRecordId);
            sb.Append(" researchRef=" + hasRef);
            ConstructionSystem? cs = world.SystemOf<ConstructionSystem>();
            sb.Append(" buildData=" + (cs != null && cs.Data(HouseData.TaxBoxRecordId) != null));
            ResearchState? rs = world.Players.Factions.Count > 0 ? world.Players.Factions[0].Research : null;
            if (rs != null)
            {
                sb.Append(" unlocked=" + rs.IsUnlocked(HouseData.TaxBoxRecordId) + " offered=" + rs.Offered(world.CopperDrills, world.StockBuildings).Contains(HouseData.TaxBoxRecordId));
                sb.Append(" storageTechOffered=" + rs.IsUnlocked("1459-gamedata.base"));
            }
            return sb.ToString();
        }
        if (verb == "placebox")
        {
            if (_enqueue == null)
            {
                return "no enqueue";
            }
            Vector3 me2 = default;
            bool found2 = false;
            CharacterTable ch2 = world.Characters;
            for (int i = 0; i < ch2.HighWater && !found2; i++)
            {
                if (!ch2.Next[i].Alive) continue;
                CharacterCold? c2 = ch2.Cold(i);
                if (c2 != null && c2.IsPlayer) { me2 = ch2.Next[i].Position; found2 = true; }
            }
            if (!found2) return "no player character";
            var plan = new PlannedBuilding(HouseData.TaxBoxRecordId, new Vector3(me2.X + 60f, me2.Y, me2.Z + 60f), Quaternion.Identity);
            _enqueue(new DebugPlacePlayerBuildings(new[] { plan }) { Tick = world.Tick });
            return "placebox enqueued at " + (me2.X + 60f).ToString("0") + "," + (me2.Z + 60f).ToString("0");
        }
        // 测试钩子：在玩家旁造一个“在建”工地（complete=false，绕过放置校验）
        if (verb == "payplace")
        {
            ConstructionSystem? pcs = world.SystemOf<ConstructionSystem>();
            if (pcs == null) return "no construction system";
            Vector3 me3 = default;
            bool found3 = false;
            CharacterTable ch3 = world.Characters;
            for (int i = 0; i < ch3.HighWater && !found3; i++)
            {
                if (!ch3.Next[i].Alive) continue;
                CharacterCold? c3 = ch3.Cold(i);
                if (c3 != null && c3.IsPlayer) { me3 = ch3.Next[i].Position; found3 = true; }
            }
            if (!found3) return "no player character";
            var plan3 = new PlannedBuilding(HouseData.TaxBoxRecordId, new Vector3(me3.X + 60f, me3.Y, me3.Z + 60f), Quaternion.Identity);
            var bd3 = pcs.Data(plan3.Record);
            if (bd3 == null) return "no build data for " + plan3.Record;
            System.Reflection.MethodInfo? newSite = typeof(ConstructionSystem).GetMethod("NewSite", BindingFlags.Instance | BindingFlags.NonPublic);
            if (newSite == null) return "no NewSite method";
            BuildSite uc = (BuildSite)newSite.Invoke(pcs, new object?[] { world, plan3, bd3, false, world.Player.Faction, true, false, false, -1, null, null })!;
            RebuildPaySites(world);
            return "payplace id=" + uc.Id + " rec=" + uc.Record + " owner=" + uc.Owner + " complete=" + uc.Complete + " target=" + uc.Target + " mats=" + uc.Materials.Length + " at=" + uc.Position.X.ToString("0") + "," + uc.Position.Z.ToString("0");
        }
        if (verb == "paylist")
        {
            RebuildPaySites(world);
            sb.Append("money=" + world.Player.Money + " sites=" + _paySites.Count);
            foreach (HousePaySiteView pps in _paySites) sb.Append("\n  id=" + pps.Id + " cost=" + pps.Cost);
            return sb.ToString();
        }
        if (verb.StartsWith("paybuild:", StringComparison.Ordinal))
        {
            if (_enqueue == null) return "no enqueue";
            string pbid = verb.Substring("paybuild:".Length);
            _enqueue(new HousePayBuildCommand(pbid) { Tick = world.Tick });
            return "paybuild enqueued " + pbid;
        }
        if (verb.StartsWith("payinfo:", StringComparison.Ordinal))
        {
            string qid = verb.Substring("payinfo:".Length);
            BuildSite? qs = world.Buildings.Find(qid);
            if (qs == null) return "payinfo: no site " + qid + " money=" + world.Player.Money;
            sb.Append("payinfo id=" + qs.Id + " rec=" + qs.Record + " owner=" + qs.Owner + " complete=" + qs.Complete + " progress=" + qs.Progress + "/" + qs.Target + " money=" + world.Player.Money);
            foreach (MaterialSlot msl in qs.Materials) sb.Append(" [" + msl.Item + " " + msl.Delivered + "/" + msl.Required + "]");
            return sb.ToString();
        }
        if (verb == "box")
        {
            if (world.Player.Faction < 0) return "no player faction";
            foreach (HouseTownState bst in _states.Values)
            {
                if (bst.Site < 0 || bst.Site >= _data.Sites.Count) continue;
                TownSite bsite = _data.Sites[bst.Site];
                if (FindTaxBox(world, bsite, out Vector3 bpos, out string bid))
                {
                    Inventory? stg = TaxBoxStorage(world, bid);
                    sb.Append("box site=" + bst.Site + " id=" + bid + " at=" + bpos.X.ToString("0") + "," + bpos.Z.ToString("0") + " items=" + (stg?.Items.Count ?? -1));
                    if (stg != null) foreach (ItemInstance it in stg.Items) sb.Append(" [" + it.Record + " x" + it.Quantity + "]");
                    sb.Append("\n");
                }
                else
                {
                    sb.Append("box site=" + bst.Site + ": none\n");
                }
            }
            if (sb.Length == 0) sb.Append("no captured towns");
            return sb.ToString();
        }
        if (verb == "settle")
        {
            double nowHours = world.GameHours;
            foreach (HouseTownState st in _states.Values)
            {
                st.LastTax = nowHours - TaxPeriodHours;
            }
            StepTax(world);
            sb.Append("settled; money=" + world.Player.Money);
            foreach (HouseTownState st in _states.Values)
            {
                sb.Append(" | site=" + st.Site + " mode=" + st.TaxMode + " item=" + st.GoodsItem + " pending=" + st.PendingGoods.Count);
            }
            return sb.ToString();
        }
        if (verb == "towns")
        {
            sb.Append("captured=" + _states.Count);
            foreach (HouseTownState st in _states.Values.OrderBy(s => s.Site))
            {
                sb.Append("\n" + "  site=" + st.Site + " " + st.Name + " " + HouseLogic.KindName(st.Kind, st.Tier) + " " + HouseLogic.GradeOf(st.Tier) + "级(tier " + st.Tier + " kind " + st.Kind + ") pop=" + st.Pop.ToString("0") + "/" + st.Beds + " req=" + HouseLogic.UpgradePopReq(st.Kind, st.Tier) + " beds=" + st.Beds + " civ=" + st.Civilians + " act=" + st.ActualResidents + " tax=" + (st.TaxMode == 0 ? "money" : st.GoodsItem) + " switched=" + st.Switched + " respawned=" + st.Respawned + " pending=" + st.PendingGoods.Count);
            }
            return sb.ToString();
        }
        // near: nearest town to the first player character
        CharacterTable chars = world.Characters;
        int high = chars.HighWater;
        Vector3 me = default;
        bool found = false;
        for (int i = 0; i < high && !found; i++)
        {
            if (!chars.Next[i].Alive) continue;
            CharacterCold? cold = chars.Cold(i);
            if (cold != null && cold.IsPlayer)
            {
                me = chars.Next[i].Position;
                found = true;
            }
        }
        if (!found)
        {
            return "no player character";
        }
        int best = -1;
        float bestD = float.MaxValue;
        for (int s = 0; s < _data.Sites.Count; s++)
        {
            Vector3 p = _data.Sites[s].Position;
            float dx = p.X - me.X, dz = p.Z - me.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 < bestD) { bestD = d2; best = s; }
        }
        if (best < 0) return "no sites";
        TownSite ts = _data.Sites[best];
        GameRecord? rec = _data.Db.Find(ts.Record.Id);
        int faction = _data.FactionOfSite(best);
        int armed = CountArmedAlive(world, chars, best, ts, faction);
        sb.Append("near site=" + best + " name=" + ts.Town.Name + " type=" + ts.Town.Type + " faction=" + FactionNameOf(ts.Record.Faction ?? "") + " (" + (ts.Record.Faction ?? "") + ")");
        string siteFactionId = _data.FactionId(faction) ?? "";
        sb.Append(" at=" + ts.Position.X.ToString("0") + "," + ts.Position.Z.ToString("0") + " siteFaction=" + FactionNameOf(siteFactionId) + " dist=" + MathF.Sqrt(bestD).ToString("0") + " radius=" + ts.Town.Radius.ToString("0") + " capturable=" + (rec != null && HouseData.IsCapturableTownRecord(_data.Db, rec)));
        sb.Append(" level=" + HouseLogic.ComputeLevel(_data.Db, ts) + " armedAlive=" + armed + " seenArmed=" + _seenArmed.Contains(best) + " captured=" + _states.ContainsKey(best) + " buildings=" + ts.Buildings.Count);
        List<HouseGoodView> goods = HouseLogic.GoodsOf(_data.Db, ts, _machines);
        sb.Append("\n" + "  goods:");
        try
        {
            FactionData? of = null;
            if (ts.Record.Faction != null)
            {
                int fi = _data.FactionIndex(ts.Record.Faction);
                if (fi >= 0) of = _data.FactionRecord(fi);
            }
            string? playerFactionId = _data.PlayerFaction >= 0 ? _data.FactionRecord(_data.PlayerFaction).Id : null;
            var housed = ResidentHomes.Assign(_data.Db, ts.Record, of, ts.Buildings, playerFactionId, _data.PlayerOwnedIn(world, best), null);
            sb.Append("\n  housed=" + housed.Count + " entries=" + ResidentHomes.Entries(ts.Record, of).Count + " factionRes=" + (of != null ? of.Residents.Count : -1) + " townRes=" + ts.Record.Residents.Count);
        }
        catch (Exception e)
        {
            sb.Append("\n  assignErr=" + e.Message);
        }
        foreach (HouseGoodView g in goods)
        {
            sb.Append(" " + g.Name + "(" + g.ItemId + " x" + g.PerDay + ")");
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 存档

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(2); // 版本 2：加 Tier/Kind/Pop/PopAt
        w.Write(_states.Count);
        foreach (HouseTownState st in _states.Values)
        {
            w.Write(st.Site);
            w.Write(st.Tier);
            w.Write(st.Kind);
            w.Write(st.Pop);
            w.Write(st.PopAt);
            w.Write(st.Name);
            w.Write(st.OriginalFactionId);
            w.Write(st.CapturedAt);
            w.Write(st.LastTax);
            w.Write(st.TaxMode);
            w.Write(st.GoodsItem);
            w.Write(st.ManualParent);
            w.Write(st.Switched);
            w.Write(st.Respawned);
            w.Write(st.PendingGoods.Count);
            foreach (var kv in st.PendingGoods)
            {
                w.Write(kv.Key);
                w.Write(kv.Value);
            }
        }
        w.Write(_seenArmed.Count);
        foreach (int site in _seenArmed)
        {
            w.Write(site);
        }
    }

    public void Read(Stream stream)
    {
        try
        {
            using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            int version = r.ReadInt32();
            if (version != 1 && version != 2)
            {
                return;
            }
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                HouseTownState st = new HouseTownState();
                st.Site = r.ReadInt32();
                if (version >= 2)
                {
                    st.Tier = Math.Clamp(r.ReadInt32(), 0, HouseLogic.TierMax);
                    st.Kind = r.ReadByte();
                    st.Pop = r.ReadDouble();
                    st.PopAt = r.ReadDouble();
                }
                else
                {
                    r.ReadInt32(); // 旧 Level（按建筑算的等级），不再使用
                    st.Tier = 0;
                    st.Kind = 255; // Ready 时按原城镇记录类型补算
                    st.Pop = 0;
                    st.PopAt = 0;
                }
                st.Name = r.ReadString();
                st.OriginalFactionId = r.ReadString();
                st.CapturedAt = r.ReadDouble();
                st.LastTax = r.ReadDouble();
                st.TaxMode = r.ReadByte();
                st.GoodsItem = r.ReadString();
                st.ManualParent = r.ReadInt32();
                st.Switched = r.ReadBoolean();
                st.Respawned = r.ReadBoolean();
                int pending = r.ReadInt32();
                for (int p = 0; p < pending; p++)
                {
                    string item = r.ReadString();
                    int count = r.ReadInt32();
                    st.PendingGoods[item] = count;
                }
                _states[st.Site] = st;
            }
            int seen = r.ReadInt32();
            for (int i = 0; i < seen; i++)
            {
                _seenArmed.Add(r.ReadInt32());
            }
        }
        catch
        {
        }
    }
}
