#nullable enable
// KenshiExecute — Meitou (Kenshi Newland) code mod.
// 在「小队 AI」面板里新增一个「处决」开关：
// 打开后，不在交战中的玩家小队成员会走到附近（约 50 米）倒地但未死的敌对目标旁边，
// 播放 "chop down static" 处决动作并用 CombatSystem.Execute 把目标杀掉。
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace KenshiExecute;

public sealed class ExecuteMod : IMod, IModDataPhase
{
    public const string ModId = "KenshiExecute";

    // 模组目标类型（TaskType）必须从 1000 起
    public const TaskType ExecuteGoalType = (TaskType)1000;

    // 写入 FCS 数据的 AiTask 记录 id 与玩家派系记录 id
    public const string TaskRecordId = "KenshiExecute_ExecuteTask";
    public const string PlayerFactionRecord = "204-gamedata.base";

    public void Initialize(ModContext context)
    {
        context.AddGoalType(ExecuteGoalType, "Execute downed enemies");
        context.RegisterSnapshotExtra<ExecutePanelState>("squad-ai", new ExecutePanelCodec());
        context.AddUi(new ExecuteUiExtension());
        context.AddConsoleCommand("kenshi-execute", "kenshi-execute [on|off]", "打开/关闭「处决」小队 AI 选项；不带参数时显示当前状态", ConsoleCommand);
        context.AddSystem("kenshi-execute", _ => new ExecuteSystem(context.Population), SystemAnchor.End);
        context.Log("KenshiExecute loaded: squad AI option 处决");
    }

    private static string ConsoleCommand(ConsoleCommandContext context)
    {
        bool current = false;
        IReadOnlyList<object> extras = context.Snapshot.Extras;
        for (int i = 0; i < extras.Count; i++)
        {
            if (extras[i] is ExecutePanelState state)
            {
                current = state.Enabled;
                break;
            }
        }
        if (context.Arguments.Count == 0)
        {
            return current ? "处决: on" : "处决: off";
        }
        string text = context.Arguments[0].Trim().ToLowerInvariant();
        bool on;
        if (text == "on" || text == "1" || text == "true") on = true;
        else if (text == "off" || text == "0" || text == "false") on = false;
        else return "usage: kenshi-execute [on|off]";
        context.Enqueue(new ExecuteToggleCommand(on) { Tick = context.Tick });
        return on ? "处决: on" : "处决: off";
    }

    // 数据阶段：给玩家派系（204-gamedata.base）的 AI Goals 加一条自定义 AiTask，
    // 这样 PlayerOwnGoals 会把我们的目标放进玩家角色的 RaceGoals 里参与 AI 决策。
    public void EditData(ModDataContext context)
    {
        FcsRecord task = context.Add(TaskRecordId, FcsRecordType.AiTask, "Execute downed enemies");
        task.Ints["classification"] = (int)TaskPriority.Urgent; // 3：优先于普通工作
        task.Ints["ending"] = (int)TaskEndEvent.Nothing;        // 0
        task.Ints["enum"] = (int)ExecuteGoalType;               // 1000
        task.Ints["targeting"] = (int)TaskTargetType.Self;      // 1（AI 会改写成 Specific）

        FcsRecord faction = context.Edit(PlayerFactionRecord);
        if (!faction.References.TryGetValue("AI Goals", out List<FcsReference>? goals))
        {
            goals = new List<FcsReference>();
            faction.References["AI Goals"] = goals;
        }
        goals.RemoveAll(g => g.TargetStringId == TaskRecordId);
        goals.Add(new FcsReference(TaskRecordId, 0, 100, 0));   // Value1=100 -> 权重 1.0
    }
}

public sealed class ExecutePanelState
{
    public bool Enabled { get; }

    public ExecutePanelState(bool enabled)
    {
        Enabled = enabled;
    }
}

internal sealed class ExecutePanelCodec : ISnapshotExtraCodec<ExecutePanelState>
{
    public void Write(BinaryWriter writer, ExecutePanelState extra)
    {
        writer.Write(extra.Enabled);
    }

    public ExecutePanelState Read(BinaryReader reader)
    {
        return new ExecutePanelState(reader.ReadBoolean());
    }
}

public sealed record ExecuteToggleCommand(bool On) : SimCommand, IPausedCommand;

internal sealed class ExecuteUiExtension : IUiExtension
{
    public string Id => ExecuteMod.ModId;

    public void Register(UiRegistration registration)
    {
        registration.AddSquadAiOptions(Options);
    }

    private static IEnumerable<UiSquadAiOption> Options(UiSquadAiContext context)
    {
        bool on = false;
        IReadOnlyList<object> extras = context.Snapshot.Extras;
        for (int i = 0; i < extras.Count; i++)
        {
            if (extras[i] is ExecutePanelState state)
            {
                on = state.Enabled;
                break;
            }
        }
        bool next = !on;
        yield return new UiSquadAiOption(
            "处决",
            "打开后，不在交战中的小队成员会寻找附近（约 50 米）倒地但未死的敌对目标并上前处决。",
            on,
            () => context.Enqueue(new ExecuteToggleCommand(next) { Tick = context.Tick }));
    }
}

internal sealed class ExecuteSystem : ITickSystem, IWorldReady, IPausedCommandHandler, ISnapshotSource, IChooserOwner, IModGoal, IModSaveData
{
    private const string ChopClip = "chop down static";

    // 世界单位：10 = 1 米（角色默认 footprint 4 = 0.4 米，跑速上限 55 = 5.5 米/秒）
    private const float SearchRadius = 500f;   // 50 米内寻找目标
    private const float StopReach = 20f;       // 站定后额外距离容差（2 米）
    private const float ReachSlack = 25f;      // 高度差容差（2.5 米）
    private const float ChopSeconds = 1.5f;
    private const float BlowAt = 0.55f;        // 与游戏里囚犯处决一致：0.55 * 1.5 秒一刀
    private const int MaxWalks = 3;
    private const int MaxBlows = 50;
    private const float DesireValue = 2f;
    private const float IgnoreSeconds = 120f;
    private const float WalkWaitSeconds = 2.5f;

    private enum JobPhase : byte
    {
        Walk,
        Work
    }

    private sealed class ExecuteJob
    {
        public readonly CharacterId Worker;
        public readonly CharacterId Target;
        public JobPhase Phase;
        public float Time;
        public int Walks;
        public int Blows;
        public long NextWalkTick;

        public ExecuteJob(CharacterId worker, CharacterId target)
        {
            Worker = worker;
            Target = target;
        }
    }

    private readonly PopulationData _data;
    private readonly Dictionary<int, ExecuteJob> _jobs = new Dictionary<int, ExecuteJob>();
    private readonly Dictionary<long, long> _ignored = new Dictionary<long, long>();
    private readonly List<int> _scratch = new List<int>();
    private readonly List<long> _expired = new List<long>();
    private static readonly Dictionary<int, CharacterId> s_empty = new Dictionary<int, CharacterId>();
    private volatile Dictionary<int, CharacterId> _candidates = s_empty;
    private volatile bool _enabled;

    public ExecuteSystem(PopulationData data)
    {
        _data = data;
    }

    // ---------------------------------------------------------------- lifecycle

    public void Ready(World world, bool fromSave)
    {
        _jobs.Clear();
        _ignored.Clear();
        _candidates = s_empty;
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        for (int i = 0; i < commands.Count; i++)
        {
            if (commands[i] is ExecuteToggleCommand cmd)
            {
                bool on = cmd.On;
                if (_enabled == on)
                {
                    continue;
                }
                _enabled = on;
                if (!on)
                {
                    AbortAll(world);
                }
            }
        }
    }

    public void SlowWorld(World world)
    {
        long tick = world.Tick;
        if (_ignored.Count > 0)
        {
            _expired.Clear();
            foreach (KeyValuePair<long, long> kv in _ignored)
            {
                if (kv.Value <= tick) _expired.Add(kv.Key);
            }
            for (int i = 0; i < _expired.Count; i++) _ignored.Remove(_expired[i]);
        }
        if (_jobs.Count > 0)
        {
            StepJobs(world);
        }
        if (!_enabled)
        {
            if (_candidates.Count > 0) _candidates = s_empty;
            return;
        }
        RebuildCandidates(world);
    }

    public object? Publish(World world)
    {
        return new ExecutePanelState(_enabled);
    }

    public void Write(Stream stream)
    {
        stream.WriteByte(_enabled ? (byte)1 : (byte)0);
    }

    public void Read(Stream stream)
    {
        int b = stream.ReadByte();
        _enabled = b == 1;
        _jobs.Clear();
        _candidates = s_empty;
    }

    // ---------------------------------------------------------------- mod goal

    void IChooserOwner.Register(ChooserRegistry chooser)
    {
        chooser.Goal(ExecuteMod.ExecuteGoalType, this);
    }

    public float Desire(in ModGoalAsk ask)
    {
        if (!_enabled) return 0f;
        if (!ask.PlayerSide) return 0f;
        if (!ask.Self.Alive) return 0f;
        if (ask.InCombat) return 0f;
        if (!ask.Carrying.IsNone) return 0f;
        if ((ask.Orders & (CharacterOrders.Hold | CharacterOrders.Passive)) != 0) return 0f;
        Dictionary<int, CharacterId> map = _candidates;
        if (map.Count == 0) return 0f;
        return map.ContainsKey(ask.Slot) ? DesireValue : 0f;
    }

    public bool Start(World world, in ModGoalStart ask)
    {
        if (!_enabled) return false;
        CharacterTable chars = world.Characters;
        int slot = ask.Slot;
        if (!chars.TryResolveNext(ask.Id, out int wSlot) || wSlot != slot) return false;
        if (_jobs.ContainsKey(slot)) return false;
        CharacterCold? wc = chars.Cold(slot);
        if (wc == null || !WorkerEligible(world, slot, wc)) return false;

        HashSet<long> claimed = ClaimedTargets();
        int tSlot = FindTarget(world, slot, wc, claimed);
        if (tSlot < 0) return false;

        ExecuteJob job = new ExecuteJob(ask.Id, chars.IdOf(tSlot));
        _jobs[slot] = job;
        return true;
    }

    public void End(World world, int slot, CharacterId id, TaskType type, ModGoalEnd why)
    {
        if (!_jobs.TryGetValue(slot, out ExecuteJob? job) || job.Worker != id) return;
        _jobs.Remove(slot);
        CharacterTable chars = world.Characters;
        if (chars.TryResolveNext(job.Worker, out int wSlot))
        {
            CharacterCold? wc = chars.Cold(wSlot);
            if (wc != null && wc.ActionClip == ChopClip) wc.ActionClip = null;
        }
    }

    // ---------------------------------------------------------------- candidates

    private void RebuildCandidates(World world)
    {
        CharacterTable chars = world.Characters;
        int high = chars.HighWater;
        Dictionary<int, CharacterId> map = new Dictionary<int, CharacterId>();
        HashSet<long> claimed = new HashSet<long>();
        long tick = world.Tick;

        // 正在处决的成员保持候选，这样 AI 不会把目标丢掉
        foreach (KeyValuePair<int, ExecuteJob> kv in _jobs)
        {
            int slot = kv.Key;
            ExecuteJob job = kv.Value;
            if (!chars.TryResolveNext(job.Worker, out int wSlot) || wSlot != slot) continue;
            CharacterCold? wc = chars.Cold(slot);
            if (wc == null || !WorkerEligible(world, slot, wc)) continue;
            if (!chars.TryResolveNext(job.Target, out int tSlot)) continue;
            CharacterCold? tc = chars.Cold(tSlot);
            if (tc == null || !TargetEligible(world, wc.Faction, tc, tSlot, tick)) continue;
            map[slot] = job.Target;
            claimed.Add(Pack(job.Target));
        }

        for (int slot = 0; slot < high; slot++)
        {
            if (map.ContainsKey(slot)) continue;
            if (!chars.Next[slot].Alive) continue;
            CharacterCold? wc = chars.Cold(slot);
            if (wc == null || !WorkerEligible(world, slot, wc)) continue;
            int tSlot = FindTarget(world, slot, wc, claimed);
            if (tSlot < 0) continue;
            CharacterId tid = chars.IdOf(tSlot);
            map[slot] = tid;
            claimed.Add(Pack(tid));
        }

        _candidates = map;
    }

    private HashSet<long> ClaimedTargets()
    {
        HashSet<long> claimed = new HashSet<long>();
        foreach (ExecuteJob job in _jobs.Values) claimed.Add(Pack(job.Target));
        return claimed;
    }

    private static bool WorkerEligible(World world, int slot, CharacterCold wc)
    {
        if (!wc.IsPlayer) return false;
        if (!world.Characters.Next[slot].Alive) return false;
        if (wc.InCombat || wc.Fleeing) return false;
        if (!wc.CarriedBy.IsNone) return false;
        if (wc.InSomething != HeldState.None) return false;
        if (!wc.Carrying.IsNone) return false;
        if (wc.OrderQueue.Count > 0) return false;
        if ((wc.Orders & (CharacterOrders.Hold | CharacterOrders.Passive)) != 0) return false;
        MedicalState? med = wc.Medical;
        if (med == null || med.Incapacitated) return false;
        if (wc.Fighter == null || wc.Stats == null || wc.Race == null) return false;
        return true;
    }

    private bool TargetEligible(World world, int workerFaction, CharacterCold tc, int tSlot, long tick)
    {
        if (tc.IsPlayer) return false;
        MedicalState? med = tc.Medical;
        if (med == null || med.Dead) return false;
        if (!med.Incapacitated && !med.PlayingDead) return false;
        if (tc.Race == null || tc.Stats == null) return false;
        if (!tc.CarriedBy.IsNone) return false;
        if (tc.InSomething != HeldState.None) return false;
        if (tc.Faction == workerFaction) return false;
        if (_data.IsPlayerFaction(world, tc.Faction)) return false;
        if (!_data.Relations.IsHostile(workerFaction, tc.Faction)) return false;
        if (tc.SlaveState == 1 && tc.SlaveOwner == workerFaction) return false;
        if (tick < 0) return false;
        return true;
    }

    // returns target slot, or -1 when no valid target nearby
    private int FindTarget(World world, int workerSlot, CharacterCold wc, HashSet<long>? skip)
    {
        CharacterTable chars = world.Characters;
        int high = chars.HighWater;
        Vector3 pos = chars.Next[workerSlot].Position;
        float bestD2 = SearchRadius * SearchRadius;
        int best = -1;
        long tick = world.Tick;
        int wf = wc.Faction;
        for (int t = 0; t < high; t++)
        {
            if (!chars.Next[t].Alive) continue;
            CharacterCold? tc = chars.Cold(t);
            if (tc == null) continue;
            MedicalState? med = tc.Medical;
            if (med == null || med.Dead) continue;
            if (!med.Incapacitated && !med.PlayingDead) continue;
            if (tc.Faction == wf) continue;
            if (!tc.CarriedBy.IsNone || tc.InSomething != HeldState.None) continue;
            Vector3 p = chars.Next[t].Position;
            float dx = p.X - pos.X;
            float dz = p.Z - pos.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 >= bestD2) continue;
            if (skip != null)
            {
                CharacterId tid = chars.IdOf(t);
                if (skip.Contains(Pack(tid))) continue;
            }
            if (_ignored.Count > 0 && IsIgnored(chars.IdOf(t), tick)) continue;
            if (!TargetEligible(world, wf, tc, t, tick)) continue;
            best = t;
            bestD2 = d2;
        }
        return best;
    }

    // ---------------------------------------------------------------- jobs

    private void StepJobs(World world)
    {
        CharacterTable chars = world.Characters;
        float dt = world.TickSeconds;
        long tick = world.Tick;
        CombatSystem? combat = null;
        _scratch.Clear();
        foreach (int key in _jobs.Keys) _scratch.Add(key);

        for (int i = 0; i < _scratch.Count; i++)
        {
            int slot = _scratch[i];
            if (!_jobs.TryGetValue(slot, out ExecuteJob? job)) continue;
            if (!chars.TryResolveNext(job.Worker, out int wSlot) || wSlot != slot)
            {
                _jobs.Remove(slot);
                continue;
            }
            CharacterCold? wc = chars.Cold(wSlot);
            if (wc == null)
            {
                _jobs.Remove(slot);
                continue;
            }
            if (!_enabled || !ModGoals.Holds(world, wSlot, ExecuteMod.ExecuteGoalType))
            {
                // 职责已经被游戏释放（玩家下达了指令、进入战斗、重新规划……）或开关已关
                if (wc.ActionClip == ChopClip) wc.ActionClip = null;
                _jobs.Remove(slot);
                continue;
            }
            if (!WorkerEligible(world, slot, wc))
            {
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }
            if (!chars.TryResolveNext(job.Target, out int tSlot))
            {
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }
            CharacterCold? tc = chars.Cold(tSlot);
            if (tc == null || !TargetEligible(world, wc.Faction, tc, tSlot, tick))
            {
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }

            job.Time += dt;
            ref CharacterHot wh = ref chars.Next[wSlot];
            Vector3 wp = wh.Position;
            Vector3 tp = chars.Next[tSlot].Position;
            float dx = tp.X - wp.X;
            float dz = tp.Z - wp.Z;
            float d2 = dx * dx + dz * dz;
            float dy = MathF.Abs(tp.Y - wp.Y);
            float reach = CombatSteering.Radius(tc) + StopReach;

            if (job.Phase == JobPhase.Walk)
            {
                if (d2 <= reach * reach && dy <= ReachSlack)
                {
                    TaskStart.Stand(chars, wSlot);
                    job.Phase = JobPhase.Work;
                    job.Time = 0f;
                    job.Blows = 0;
                    wc.ActionClip = ChopClip;
                    if (d2 > 0.0001f) wh.Yaw = MathF.Atan2(dx, dz);
                    continue;
                }
                RunningTask? running = wc.Running;
                bool walking = chars.Next[wSlot].Task == (byte)CharacterTask.GoTo
                    && running != null
                    && running.Source == TaskSource.Goal
                    && running.Row == ExecuteMod.ExecuteGoalType
                    && wc.WalkEnd != WalkEnd.Failed;
                if (walking) continue;
                if (job.Walks > 0 && tick < job.NextWalkTick) continue;
                if (job.Walks >= MaxWalks)
                {
                    Ignore(world, job.Target, tick);
                    FinishJob(world, slot, job, releaseDuty: true);
                    continue;
                }
                StartResult res = TaskStart.Walk(world, wSlot, tp, wc.RunSpeed, ExecuteMod.ExecuteGoalType, TaskSource.Goal);
                if (res == StartResult.Started)
                {
                    job.Walks++;
                    job.NextWalkTick = tick + SecondsToTicks(world, WalkWaitSeconds);
                }
                else if (res == StartResult.Ordered)
                {
                    FinishJob(world, slot, job, releaseDuty: true);
                }
                else
                {
                    job.Walks++;
                    job.NextWalkTick = tick + SecondsToTicks(world, WalkWaitSeconds);
                    if (job.Walks >= MaxWalks)
                    {
                        Ignore(world, job.Target, tick);
                        FinishJob(world, slot, job, releaseDuty: true);
                    }
                }
                continue;
            }

            // Phase: Work
            if (d2 > reach * reach * 2.25f || dy > ReachSlack * 2f)
            {
                job.Phase = JobPhase.Walk;
                job.Time = 0f;
                job.Walks = Math.Min(job.Walks, MaxWalks - 1);
                job.NextWalkTick = 0;
                continue;
            }
            if (d2 > 0.0001f) wh.Yaw = MathF.Atan2(dx, dz);
            if (wc.ActionClip != ChopClip) wc.ActionClip = ChopClip;
            if (chars.Next[wSlot].Task != (byte)CharacterTask.Idle)
            {
                TaskStart.Stand(chars, wSlot);
            }
            float interval = ((float)job.Blows + BlowAt) * MathF.Max(ChopSeconds, 0.1f);
            if (job.Time < interval) continue;
            if (combat == null) combat = world.SystemOf<CombatSystem>();
            if (combat == null)
            {
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }
            job.Blows++;
            bool died;
            try
            {
                died = combat.Execute(world, wSlot, tSlot, job.Blows);
            }
            catch
            {
                died = false;
            }
            bool gone = !chars.TryResolveNext(job.Target, out int tSlot2);
            CharacterCold? tc2 = gone ? null : chars.Cold(tSlot2);
            if (died || gone || tc2 == null || tc2.Medical == null || tc2.Medical.Dead)
            {
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }
            if (!tc2.Medical.Incapacitated && !tc2.Medical.PlayingDead)
            {
                // 目标醒了 / 不再倒地：交回正常 AI
                FinishJob(world, slot, job, releaseDuty: true);
                continue;
            }
            if (job.Blows >= MaxBlows)
            {
                Ignore(world, job.Target, tick);
                FinishJob(world, slot, job, releaseDuty: true);
            }
        }
    }

    private void FinishJob(World world, int slot, ExecuteJob job, bool releaseDuty)
    {
        if (_jobs.TryGetValue(slot, out ExecuteJob? cur) && ReferenceEquals(cur, job))
        {
            _jobs.Remove(slot);
        }
        CharacterTable chars = world.Characters;
        if (chars.TryResolveNext(job.Worker, out int wSlot))
        {
            CharacterCold? wc = chars.Cold(wSlot);
            if (wc != null && wc.ActionClip == ChopClip) wc.ActionClip = null;
            if (releaseDuty)
            {
                try
                {
                    if (ModGoals.Holds(world, wSlot, ExecuteMod.ExecuteGoalType))
                    {
                        ModGoals.Done(world, wSlot, ExecuteMod.ExecuteGoalType);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private void AbortAll(World world)
    {
        if (_jobs.Count == 0)
        {
            _candidates = s_empty;
            return;
        }
        _scratch.Clear();
        foreach (int key in _jobs.Keys) _scratch.Add(key);
        for (int i = 0; i < _scratch.Count; i++)
        {
            int slot = _scratch[i];
            if (_jobs.TryGetValue(slot, out ExecuteJob? job))
            {
                FinishJob(world, slot, job, releaseDuty: true);
            }
        }
        _jobs.Clear();
        _candidates = s_empty;
    }

    // ---------------------------------------------------------------- helpers

    private static long Pack(CharacterId id)
    {
        return ((long)id.Slot << 32) | (uint)id.Generation;
    }

    private void Ignore(World world, CharacterId target, long tick)
    {
        _ignored[Pack(target)] = tick + SecondsToTicks(world, IgnoreSeconds);
    }

    private bool IsIgnored(CharacterId target, long tick)
    {
        return _ignored.TryGetValue(Pack(target), out long until) && tick < until;
    }

    private static long SecondsToTicks(World world, float seconds)
    {
        float dt = world.TickSeconds;
        if (dt <= 0f) return 1L;
        return (long)MathF.Ceiling(seconds / dt);
    }
}
