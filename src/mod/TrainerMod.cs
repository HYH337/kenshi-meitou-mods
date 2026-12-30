#nullable disable
// KenshiTrainer — Meitou (Kenshi Newland) code mod.
// Runs inside MeitouClient and applies the six trainer functions through the
// game's own simulation API. Controlled by KenshiTrainer.exe over a named pipe.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Meitou.Data;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Production;

namespace KenshiTrainer;

public sealed class TrainerMod : IMod
{
    internal const string PipeName = "MeitouKenshiTrainer_v1";
    internal const string GodKey = "kenshitrainer.god";
    internal const string CarryKey = "kenshitrainer.carry";
    internal const float CarryScale = 1000f;
    internal const int StackTarget = 99;
    internal const long MoneyStep = 10000;

    public void Initialize(ModContext context)
    {
        TrainController controller = new TrainController(context);
        context.AddSystem("kenshi-trainer", _ => new TrainSystem(controller), SystemAnchor.End);
        controller.Start();
        context.Log("KenshiTrainer loaded (pipe " + PipeName + ")");
    }
}

internal sealed class TrainSystem : ITickSystem, IWorldReady, IPausedCommandHandler, IExperienceFilter
{
    private readonly TrainController _controller;
    private bool _xpAttached;

    public TrainSystem(TrainController controller)
    {
        _controller = controller;
    }

    public void Ready(World world, bool fromSave)
    {
        _controller.OnWorldReady(world);
        if (!_xpAttached)
            _xpAttached = _controller.AttachExperienceFilter(world, this);
    }

    // Normal ticks call Inputs for every system; paused interface commands call it
    // for IPausedCommandHandler systems, so the trainer also works while the game is paused.
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        _controller.OnTick(world);
    }

    // 经验过滤器：只放大当前选中角色的经验获取
    public float Gain(World world, in ExperienceGain gain)
    {
        float amount = gain.Amount;
        int mult = _controller.TrainMultiplier;
        if (mult > 1 && amount > 0f)
        {
            CharacterId c = gain.Character;
            long packed = TrainController.Pack(c);
            if (packed != TrainController.Pack(CharacterId.None) && packed == _controller.TrainTargetPacked)
                return amount * mult;
        }
        return amount;
    }
}

internal sealed record TrainerWakeCommand : SimCommand, IPausedCommand;

internal sealed class TrainRequest
{
    public string Name = "";
    public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
    public string Reply = "ERR|timeout";
    // 0 pending, 1 claimed by the tick thread, 2 cancelled by the pipe thread
    public int State;
}

internal sealed class TrainController
{
    private readonly ModContext _ctx;
    private readonly GameDatabase _db;

    private volatile bool _god;
    private volatile bool _carry;
    private volatile bool _stack;
    private volatile int _train;
    private long _trainTargetPacked;
    private static readonly PropertyInfo? s_expFiltersProp = FindExpFiltersProp();

    private readonly ConcurrentQueue<TrainRequest> _requests = new ConcurrentQueue<TrainRequest>();
    private readonly HashSet<CharacterId> _godTracked = new HashSet<CharacterId>();
    private readonly HashSet<CharacterId> _carryTracked = new HashSet<CharacterId>();

    private readonly object _snapLock = new object();
    private long _snapMoney;
    private string _snapResearch = "";
    private string _snapPlayer = "";
    private string _snapEvent = "";
    private int _snapChars;

    private static ModifierTarget s_damageTarget = ModifierTarget.Of(BodyNumber.DamageTaken);
    private static ModifierTarget s_carryTarget = ModifierTarget.Of(BodyNumber.Carry);

    private static readonly MethodInfo? s_finishMethod = FindFinish();

    public TrainController(ModContext context)
    {
        _ctx = context;
        _db = context.Data;
    }

    private static PropertyInfo? FindExpFiltersProp()
    {
        try
        {
            return typeof(World).GetProperty("ExperienceFilters", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch
        {
            return null;
        }
    }

    public int TrainMultiplier { get { return _train; } }

    public long TrainTargetPacked { get { return Interlocked.Read(ref _trainTargetPacked); } }

    internal static long Pack(CharacterId id)
    {
        return ((long)id.Slot << 32) | (uint)id.Generation;
    }

    public bool AttachExperienceFilter(World world, ITickSystem system)
    {
        try
        {
            if (s_expFiltersProp == null) return false;
            object? filters = s_expFiltersProp.GetValue(world);
            if (filters == null) return false;
            // ExperienceFilters 类型是 internal 的，只能通过反射调用 Register / BindAll
            Type t = filters.GetType();
            MethodInfo? register = t.GetMethod("Register", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo? bindAll = t.GetMethod("BindAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (register == null || bindAll == null) return false;
            register.Invoke(filters, new object[] { system, 0 });
            bindAll.Invoke(filters, new object[] { world });
            return true;
        }
        catch (Exception ex)
        {
            SetEvent("训练倍率初始化失败: " + ex.Message);
            return false;
        }
    }

    private static MethodInfo? FindFinish()
    {
        try
        {
            foreach (MethodInfo m in typeof(ConstructionSystem).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (m.Name == "Finish")
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(World) && ps[1].ParameterType == typeof(BuildSite))
                        return m;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    // ---------------------------------------------------------------- pipe

    public void Start()
    {
        Thread t = new Thread(PipeLoop);
        t.IsBackground = true;
        t.Name = "KenshiTrainerPipe";
        t.Start();
    }

    private void PipeLoop()
    {
        while (true)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    TrainerMod.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None);
                server.WaitForConnection();
                StreamReader reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, true);
                StreamWriter writer = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                try
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string reply = HandleLine(line);
                        writer.WriteLine(reply);
                    }
                }
                catch (IOException)
                {
                    // client went away
                }
                catch (ObjectDisposedException)
                {
                }
            }
            catch (Exception ex)
            {
                try { _ctx.LogError("KenshiTrainer pipe: " + ex.Message); } catch { }
                Thread.Sleep(150);
            }
            finally
            {
                if (server != null)
                {
                    try { server.Dispose(); } catch { }
                }
            }
            Thread.Sleep(20);
        }
    }

    private string HandleLine(string raw)
    {
        try
        {
            string line = (raw ?? "").Trim();
            if (line.Length == 0) return "ERR|empty";
            string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts[0].ToUpperInvariant();
            switch (cmd)
            {
                case "PING":
                    return "PONG";
                case "STATE":
                    return BuildState();
                case "SET":
                    if (parts.Length < 3) return "ERR|usage";
                    bool on = parts[2] != "0";
                    switch (parts[1].ToLowerInvariant())
                    {
                        case "god": _god = on; Wake(); return "OK";
                        case "carry": _carry = on; Wake(); return "OK";
                        case "stack": _stack = on; Wake(); return "OK";
                        case "train":
                            {
                                int mult;
                                if (!int.TryParse(parts[2], out mult)) return "ERR|bad multiplier";
                                if (mult != 0 && mult != 10 && mult != 100) return "ERR|bad multiplier";
                                _train = mult;
                                Wake();
                                return "OK";
                            }
                        default: return "ERR|unknown toggle";
                    }
                case "PRESS":
                    if (parts.Length < 2) return "ERR|usage";
                    return Press(parts[1].ToLowerInvariant());
                default:
                    return "ERR|unknown command";
            }
        }
        catch (Exception ex)
        {
            return "ERR|" + Escape(ex.Message);
        }
    }

    private void Wake()
    {
        try { _ctx.Enqueue(new TrainerWakeCommand { Tick = 0 }); } catch { }
    }

    private string Press(string name)
    {
        TrainRequest req = new TrainRequest { Name = name };
        _requests.Enqueue(req);
        Wake();
        if (req.Done.Wait(1500))
            return req.Reply;
        // timed out: cancel if the tick thread has not claimed it yet
        if (Interlocked.CompareExchange(ref req.State, 2, 0) == 0)
            return "ERR|游戏尚未进入存档，或世界没有在运行";
        req.Done.Wait(1000);
        return req.Reply;
    }

    // ---------------------------------------------------------------- state

    private string BuildState()
    {
        lock (_snapLock)
        {
            StringBuilder sb = new StringBuilder(192);
            sb.Append("OK|{\"god\":").Append(_god ? 1 : 0);
            sb.Append(",\"carry\":").Append(_carry ? 1 : 0);
            sb.Append(",\"stack\":").Append(_stack ? 1 : 0);
            sb.Append(",\"train\":").Append(_train);
            sb.Append(",\"money\":").Append(_snapMoney);
            sb.Append(",\"chars\":").Append(_snapChars);
            sb.Append(",\"research\":\"").Append(Escape(_snapResearch)).Append('"');
            sb.Append(",\"player\":\"").Append(Escape(_snapPlayer)).Append('"');
            sb.Append(",\"event\":\"").Append(Escape(_snapEvent)).Append('"');
            sb.Append('}');
            return sb.ToString();
        }
    }

    private static string Escape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        StringBuilder sb = new StringBuilder(s!.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32) sb.Append(' ');
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private void SetEvent(string text)
    {
        lock (_snapLock) { _snapEvent = text ?? ""; }
    }

    // ---------------------------------------------------------------- tick

    public void OnWorldReady(World world)
    {
        _godTracked.Clear();
        _carryTracked.Clear();
        try
        {
            ApplyToggles(world);
            Wake();
        }
        catch (Exception ex)
        {
            SetEvent("初始化失败: " + ex.Message);
        }
    }

    public void OnTick(World world)
    {
        try
        {
            ProcessRequests(world);
            ApplyToggles(world);
            if (_stack) ApplyStack(world);
            UpdateTrainTarget(world);
            PublishSnapshot(world);
        }
        catch (Exception ex)
        {
            SetEvent("出错: " + ex.Message);
        }
    }

    private void ProcessRequests(World world)
    {
        TrainRequest? req;
        while ((req = NextRequest()) != null)
        {
            try
            {
                switch (req.Name)
                {
                    case "money": req.Reply = PressMoney(world); break;
                    case "research": req.Reply = PressResearch(world); break;
                    case "build": req.Reply = PressBuild(world); break;
                    case "fixhp": req.Reply = PressFixHp(world); break;
                    case "hunger": req.Reply = PressFillHunger(world); break;
                    default: req.Reply = "ERR|未知操作"; break;
                }
            }
            catch (Exception ex)
            {
                req.Reply = "ERR|" + Escape(ex.Message);
            }
            req.Done.Set();
        }
    }

    private TrainRequest? NextRequest()
    {
        TrainRequest req;
        while (_requests.TryDequeue(out req))
        {
            if (Interlocked.CompareExchange(ref req.State, 1, 0) == 0)
                return req;
        }
        return null;
    }

    private string PressMoney(World world)
    {
        long now = world.Player.Money + TrainerMod.MoneyStep;
        world.Player.Money = now;
        string msg = "金钱 +" + TrainerMod.MoneyStep + "，当前 " + now;
        SetEvent(msg);
        return "OK|" + msg;
    }

    private string PressFixHp(World world)
    {
        int chars = 0;
        int parts = 0;
        CharacterTable table = world.Characters;
        int high = table.HighWater;
        for (int slot = 0; slot < high; slot++)
        {
            if (!table.Next[slot].Alive) continue;
            CharacterCold? cold = table.Cold(slot);
            if (cold == null || !cold.IsPlayer) continue;
            MedicalState? med = cold.Medical;
            if (med == null) continue;
            bool touched = false;
            IReadOnlyList<HealthPart> list = med.Parts;
            for (int i = 0; i < list.Count; i++)
            {
                HealthPart part = list[i];
                if (part == null) continue;
                float max = part.MaxHp;
                if (max > 0f && part.Flesh > max)
                {
                    part.Flesh = max;
                    parts++;
                    touched = true;
                }
            }
            if (touched) chars++;
        }
        string msg;
        if (parts == 0) msg = "没有溢出的肢体血量";
        else msg = "已修复 " + chars + " 个角色的 " + parts + " 个部位（血量夹回上限）";
        SetEvent(msg);
        return "OK|" + Escape(msg);
    }

    private string PressFillHunger(World world)
    {
        int chars = 0;
        CharacterTable table = world.Characters;
        int high = table.HighWater;
        for (int slot = 0; slot < high; slot++)
        {
            if (!table.Next[slot].Alive) continue;
            CharacterCold? cold = table.Cold(slot);
            if (cold == null || !cold.IsPlayer) continue;
            MedicalState? med = cold.Medical;
            if (med == null || med.Dead) continue;
            // 与游戏自带 DebugCheats.SetHunger(300) 一致：饱食度上限 3.0
            med.Hunger = MedicalState.MaxHunger;
            med.Fed = 0f;
            chars++;
        }
        string msg = chars == 0 ? "没有可填满饱食度的小队角色" : "已填满 " + chars + " 个角色的饱食度";
        SetEvent(msg);
        return "OK|" + Escape(msg);
    }

    private void UpdateTrainTarget(World world)
    {
        if (_train <= 1)
        {
            Interlocked.Exchange(ref _trainTargetPacked, 0L);
            return;
        }
        CharacterId cur = CurrentCharacter(world);
        Interlocked.Exchange(ref _trainTargetPacked, Pack(cur));
    }

    private string PressResearch(World world)
    {
        ResearchState rs = world.Research;
        if (rs == null || rs.Queue.Count == 0)
        {
            SetEvent("当前没有正在研究的课题");
            return "OK|当前没有正在研究的课题";
        }
        string id = rs.Queue[0].Id;
        string name = ResearchName(id);
        bool ok = false;
        try
        {
            ProductionSystem? prod = world.Systems.OfType<ProductionSystem>().FirstOrDefault();
            if (prod != null) ok = prod.Learn(world, id);
        }
        catch
        {
            ok = false;
        }
        if (!ok)
        {
            try { ok = rs.Complete(_db, id); } catch { ok = false; }
        }
        if (ok)
        {
            string msg = "研究已完成：" + name;
            SetEvent(msg);
            return "OK|" + Escape(msg);
        }
        string fail = "无法完成研究：" + name;
        SetEvent(fail);
        return "ERR|" + Escape(fail);
    }

    private string PressBuild(World world)
    {
        int faction = world.Player.Faction;
        ConstructionSystem? construction = world.Systems.OfType<ConstructionSystem>().FirstOrDefault();
        List<BuildSite> sites = new List<BuildSite>();
        foreach (BuildSite s in world.Buildings.All)
        {
            if (s != null) sites.Add(s);
        }
        int total = 0;
        int done = 0;
        int failed = 0;
        foreach (BuildSite site in sites)
        {
            if (site == null || site.Complete || site.Destroyed || site.Ruined) continue;
            if (site.Owner != faction) continue;
            if (site.Target <= 0f) continue;
            total++;
            try
            {
                if (site.Materials != null)
                {
                    foreach (MaterialSlot slot in site.Materials)
                    {
                        if (slot != null) slot.Delivered = slot.Required;
                    }
                }
                site.Progress = site.Target;
                FinishSite(construction, world, site);
                done++;
            }
            catch
            {
                failed++;
            }
        }
        string msg;
        if (total == 0) msg = "没有未完工的己方工地";
        else msg = "已立即完成 " + done + " 个工地" + (failed > 0 ? "（" + failed + " 个失败）" : "");
        SetEvent(msg);
        return (failed > 0 && done == 0) ? "ERR|" + Escape(msg) : "OK|" + Escape(msg);
    }

    private static void FinishSite(ConstructionSystem? construction, World world, BuildSite site)
    {
        if (construction != null && s_finishMethod != null)
        {
            s_finishMethod.Invoke(construction, new object[] { world, site });
            return;
        }
        site.Complete = true;
        site.Destroyed = false;
        site.Upgrading = false;
        site.Ruined = false;
        site.Progress = site.Target;
        world.Buildings.Changed();
    }

    private string ResearchName(string id)
    {
        try
        {
            GameRecord? rec = _db.Find(id);
            if (rec != null && !string.IsNullOrEmpty(rec.Name)) return rec.Name;
        }
        catch
        {
        }
        return id;
    }

    // ---------------------------------------------------------------- toggles

    private void ApplyToggles(World world)
    {
        Reconcile(world, _god, TrainerMod.GodKey, s_damageTarget, ModifierOp.Multiply, 0f, _godTracked);
        Reconcile(world, _carry, TrainerMod.CarryKey, s_carryTarget, ModifierOp.Scale, TrainerMod.CarryScale, _carryTracked);
    }

    private static void Reconcile(World world, bool on, string key, ModifierTarget target, ModifierOp op, float amount, HashSet<CharacterId> tracked)
    {
        if (on)
        {
            CharacterTable chars = world.Characters;
            int high = chars.HighWater;
            for (int slot = 0; slot < high; slot++)
            {
                CharacterHot hot = chars.Next[slot];
                if (!hot.Alive) continue;
                CharacterCold? cold = chars.Cold(slot);
                if (cold == null || !cold.IsPlayer) continue;
                CharacterId cid = new CharacterId(slot, hot.Generation);
                world.Modifiers.ForCharacter(cid).Set(key, target, op, amount);
                tracked.Add(cid);
            }
        }
        else if (tracked.Count > 0)
        {
            foreach (CharacterId id in tracked)
            {
                if (id.IsNone) continue;
                if (world.Characters.TryResolveNext(id, out int _))
                {
                    try { world.Modifiers.ForCharacter(id).RemoveAll(key); } catch { }
                }
            }
            tracked.Clear();
        }
    }

    // ---------------------------------------------------------------- stack

    private void ApplyStack(World world)
    {
        CharacterId id = CurrentCharacter(world);
        if (id.IsNone) return;
        if (!world.Characters.TryResolveNext(id, out int slot)) return;
        CharacterCold? cold = world.Characters.Cold(slot);
        if (cold == null) return;
        StackInventory(cold.Inventory, 0);
    }

    private static void StackInventory(Inventory? inv, int depth)
    {
        if (inv == null || depth > 4) return;
        List<ItemInstance> items = inv.Items;
        for (int i = 0; i < items.Count; i++)
        {
            ItemInstance item = items[i];
            if (item == null) continue;
            int q = item.Quantity;
            if (q >= 2 && q != TrainerMod.StackTarget)
            {
                item.Quantity = TrainerMod.StackTarget;
            }
            Inventory? contents = item.Contents;
            if (contents != null) StackInventory(contents, depth + 1);
        }
    }

    private static CharacterId CurrentCharacter(World world)
    {
        List<CharacterId> shown = world.Player.InventoryShown;
        for (int i = shown.Count - 1; i >= 0; i--)
        {
            if (!shown[i].IsNone) return shown[i];
        }
        List<CharacterId> sel = world.Player.Selection;
        if (sel.Count > 0) return sel[0];
        return CharacterId.None;
    }

    // ---------------------------------------------------------------- snapshot

    private void PublishSnapshot(World world)
    {
        long money = 0;
        try { money = world.Player.Money; } catch { }

        string player = "";
        CharacterId cur = CurrentCharacter(world);
        if (!cur.IsNone && world.Characters.TryResolveNext(cur, out int slot))
        {
            CharacterCold? cold = world.Characters.Cold(slot);
            if (cold != null) player = cold.Name ?? "";
        }

        string research = "";
        try
        {
            ResearchState rs = world.Research;
            if (rs != null && rs.Queue.Count > 0) research = ResearchName(rs.Queue[0].Id);
        }
        catch { }

        int chars = 0;
        CharacterTable table = world.Characters;
        int high = table.HighWater;
        for (int i = 0; i < high; i++)
        {
            if (!table.Next[i].Alive) continue;
            CharacterCold? c = table.Cold(i);
            if (c != null && c.IsPlayer) chars++;
        }

        lock (_snapLock)
        {
            _snapMoney = money;
            _snapResearch = research;
            _snapPlayer = player;
            _snapChars = chars;
        }
    }
}
