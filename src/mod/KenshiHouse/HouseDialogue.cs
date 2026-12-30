#nullable enable
// 城镇居民专属对话：三套对话包（居民/守卫/商人），含主动交谈树（事件1）与看见玩家/遇敌的招呼气泡（sight 事件 67/3/66），
// 并把城镇居民用到的居民/酒吧小队模板复制一份挂上这些对话包（原派系模板不受影响）。
using System;
using System.Collections.Generic;
using System.Linq;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Modding;

namespace KenshiHouse;

internal static class HouseDialogue
{
    public const string PkgResident = "KHd_pkg_res";
    public const string PkgGuard = "KHd_pkg_guard";
    public const string PkgMerchant = "KHd_pkg_mer";
    private const string ActionTradeId = "KHd_act_trade";

    private sealed class Spec
    {
        public int Speaker = 2; // 2 = TargetIfPlayer（玩家说/玩家选项），0 = Me（NPC 说）
        public string[] Texts = Array.Empty<string>();
        public Spec[] Children = Array.Empty<Spec>();
        public bool Trade;
    }

    private static Spec Said(string text, params Spec[] children)
    {
        return new Spec { Speaker = 0, Texts = new[] { text }, Children = children };
    }

    private static Spec Pick(string text, params Spec[] children)
    {
        return new Spec { Speaker = 2, Texts = new[] { text }, Children = children };
    }

    private static Spec TradePick(string text)
    {
        return new Spec { Speaker = 2, Texts = new[] { text }, Trade = true };
    }

    private static FcsRecord New(ModDataContext ctx, string id, FcsRecordType type, string name)
    {
        FcsRecord r = ctx.Add(id, type, name);
        r.Flags = 0;
        return r;
    }

    private static void SetRoot(FcsRecord r, string[] texts, bool monologue, int repetition)
    {
        r.Bools["monologue"] = monologue;
        r.Bools["for enemies"] = false;
        r.Bools["locked"] = false;
        r.Bools["one at a time"] = false;
        r.Ints["repetition limit"] = repetition;
        r.Ints["score bonus"] = 0;
        r.Ints["target is type"] = 0;
        r.Floats["chance permanent"] = 100f;
        r.Floats["chance temporary"] = 100f;
        for (int i = 0; i < texts.Length; i++)
        {
            r.Strings["text" + i] = texts[i];
        }
    }

    private static string NextId(string key, ref int seq)
    {
        seq++;
        return "KHd_" + key + "_" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string BuildLine(ModDataContext ctx, string key, string pkgName, Spec spec, ref int seq, ref int count)
    {
        string id = NextId(key, ref seq);
        FcsRecord r = New(ctx, id, FcsRecordType.DialogueLine, pkgName + " 行" + seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        r.Ints["speaker"] = spec.Speaker;
        r.Ints["repetition limit"] = 0;
        r.Ints["score bonus"] = 0;
        r.Ints["target is type"] = 0;
        r.Floats["chance permanent"] = 100f;
        r.Floats["chance temporary"] = 100f;
        for (int i = 0; i < spec.Texts.Length; i++)
        {
            r.Strings["text" + i] = spec.Texts[i];
        }
        if (spec.Children.Length > 0)
        {
            var lines = new List<FcsReference>();
            foreach (Spec ch in spec.Children)
            {
                string cid = BuildLine(ctx, key, pkgName, ch, ref seq, ref count);
                lines.Add(new FcsReference(cid, 100, 0, 0));
            }
            r.References["lines"] = lines;
        }
        if (spec.Trade)
        {
            r.References["effects"] = new List<FcsReference> { new FcsReference(ActionTradeId, 0, 0, 0) };
        }
        count++;
        return id;
    }

    private static void BuildPackage(ModDataContext ctx, string key, string pkgId, string pkgName, string[] talkTexts, Spec[] talkChoices, (int Event, string[] Texts)[] barks, bool tradeStub, ref int seq, ref int count)
    {
        var dialogs = new List<(string Id, int Event)>();
        // 交谈根：引擎只从根记录下面的 DialogueLine 子行里选（根记录自身的 text 不显示），
        // 所以开场白是一条 speaker=0(Me，NPC 说) 的 DialogueLine，玩家选项挂在它下面。
        // 根挂在自定义事件号上（不是事件 1），NPC 才不会被引擎判成“可对话”（黄色高亮/悬停谈话指针/原版对话项）。
        string talkId = NextId(key, ref seq);
        FcsRecord root = New(ctx, talkId, FcsRecordType.Dialogue, pkgName + " · 交谈");
        // monologue=true：事件不是 1 时，引擎对“没有后续选项的 NPC 回复”只在 monologue 根下才弹头顶气泡
        //（原版事件 1 视作气泡）；否则该回复既不进窗口也不弹气泡，直接消失。
        SetRoot(root, Array.Empty<string>(), monologue: true, repetition: 0);
        string openerId = BuildLine(ctx, key, pkgName, new Spec { Speaker = 0, Texts = talkTexts, Children = talkChoices }, ref seq, ref count);
        root.References["lines"] = new List<FcsReference> { new FcsReference(openerId, 100, 0, 0) };
        count++;
        dialogs.Add((talkId, HouseData.TalkEvent));
        foreach ((int ev, string[] texts) in barks)
        {
            // 气泡根同理：必须挂一条 DialogueLine 子行才会被试选到并冒出气泡
            string bid = NextId(key, ref seq);
            FcsRecord b = New(ctx, bid, FcsRecordType.Dialogue, pkgName + " · 看见" + ev.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SetRoot(b, Array.Empty<string>(), monologue: true, repetition: 1);
            string lineId = BuildLine(ctx, key, pkgName, new Spec { Speaker = 0, Texts = texts }, ref seq, ref count);
            b.References["lines"] = new List<FcsReference> { new FcsReference(lineId, 100, 0, 0) };
            count++;
            dialogs.Add((bid, ev));
        }
        if (tradeStub)
        {
            // 事件 1 的占位根：没有子行，试选(Pick)永远选不中 → 不产生 CanTalk/可试对话；
            // 只是让引擎的 DialogueSet.Trades 看到“有交易作用”，商人仍算商人(IsTrader)，
            // 又不会被判成「无对话直接交易」(TradesWithoutTalk) 而重新变黄。
            string stubId = NextId(key, ref seq);
            FcsRecord stub = New(ctx, stubId, FcsRecordType.Dialogue, pkgName + " · 交易入口（占位）");
            SetRoot(stub, Array.Empty<string>(), monologue: false, repetition: 0);
            stub.References["effects"] = new List<FcsReference> { new FcsReference(ActionTradeId, 0, 0, 0) };
            count++;
            dialogs.Add((stubId, 1));
        }
        FcsRecord pkg = New(ctx, pkgId, FcsRecordType.DialoguePackage, pkgName);
        var refs = new List<FcsReference>();
        foreach ((string dlg, int ev) in dialogs)
        {
            refs.Add(new FcsReference(dlg, ev, 0, 0));
        }
        pkg.References["dialogs"] = refs;
        count++;
    }

    public static void Build(ModDataContext ctx, ref int count)
    {
        FcsRecord trade = New(ctx, ActionTradeId, FcsRecordType.DialogAction, "城镇居民 开始交易");
        trade.Ints["action name"] = 1;
        trade.Ints["tag"] = 0;
        count++;

        int seq = 0;

        // ---- 居民 ----
        Spec[] residentChoices =
        {
            Pick("你们在这里过得怎么样？",
                Said("日子比以前安稳多了。税赋不重，我们很知足。",
                    Pick("那就好。"))),
            Pick("这里现在归谁管？",
                Said("都听大人您的。我们只管干活、纳粮、过日子。",
                    Pick("明白。"))),
            Pick("有什么需要我帮忙的吗？",
                Said("暂时没有。要是敌人来了，守军会吹号，我们会先躲好。",
                    Pick("我会保护你们。",
                        Said("多谢大人！")))),
            Pick("好好干，我不会亏待你们的。",
                Said("愿大人长命百岁！")),
            Pick("再见。"),
        };
        BuildPackage(ctx, "res", PkgResident, "城镇居民 · 居民",
            new[]
            {
                "大人，您来了。多亏您夺回了这里，我们终于能安心过日子了。",
                "是大人啊！托您的福，镇子又有了生气。",
                "欢迎大人。我们这些居民现在都听您的。",
            },
            residentChoices,
            new (int, string[])[]
            {
                (67, new[] { "大人好！", "是大人！愿您平安。", "大人，今天也顺利吗？" }),
                (3, new[] { "你好，旅人。", "欢迎来到镇上。", "远道而来，辛苦了。" }),
                (66, new[] { "有敌人！快来人啊！", "是敌人！大家快躲起来！" }),
            },
            tradeStub: false, ref seq, ref count);

        // ---- 守卫 ----
        Spec[] guardChoices =
        {
            Pick("镇上安全吗？",
                Said("安全得很！有我们在，谁也别想动这里。")),
            Pick("敌人来了怎么办？",
                Said("立刻迎击，誓死守住镇子！")),
            Pick("继续巡逻吧。",
                Said("是，大人！")),
            Pick("再见。"),
        };
        BuildPackage(ctx, "grd", PkgGuard, "城镇居民 · 守卫",
            new[]
            {
                "大人！城镇一切安好，防卫没有问题。",
                "报告大人：驻军就位，随时听候差遣。",
                "大人，巡逻中一切正常。",
            },
            guardChoices,
            new (int, string[])[]
            {
                (67, new[] { "大人好！", "参见大人！", "大人，一切正常！" }),
                (3, new[] { "站住……哦，请自便。", "注意言行，旅人。", "这里是大人的地盘。" }),
                (66, new[] { "有敌人！吹响号角！", "敌袭！全体戒备！", "挡住他们，保护大人的镇子！" }),
            },
            tradeStub: false, ref seq, ref count);

        // ---- 商人 ----
        Spec[] merchantChoices =
        {
            TradePick("我想看看你的货。"),
            Pick("生意怎么样？",
                Said("托大人的福，货物充足，买卖兴隆。")),
            Pick("镇上的生产还好吗？",
                Said("还行。要是税定得宽些，大伙就更有奔头了。")),
            Pick("再见。"),
        };
        BuildPackage(ctx, "mer", PkgMerchant, "城镇居民 · 商人",
            new[]
            {
                "欢迎光临，大人！想看看货吗？",
                "大人，小店随时为您敞开。",
                "瞧一瞧，看一看了啊！",
            },
            merchantChoices,
            new (int, string[])[]
            {
                (67, new[] { "大人，来看看货吧！", "大人好，今天需要点什么？" }),
                (3, new[] { "来看看货吧，物美价廉！", "新货到店，客官里面请。" }),
                (66, new[] { "有敌人！别砸了我的货啊！", "救命啊！打起来了！" }),
            },
            tradeStub: true, ref seq, ref count);
    }

    // ---------------------------------------------------------------- 模板副本（挂城镇居民对话包）

    private static bool IsAnimalRecord(GameDatabase db, string id)
    {
        return db.Find(id)?.Type == FcsRecordType.AnimalCharacter;
    }

    private static int ClassOf(GameDatabase db, string id)
    {
        GameRecord? r = db.Find(id);
        if (r == null || r.Type != FcsRecordType.Character)
        {
            return -1;
        }
        return r.GetInt("NPC class", 4);
    }

    private static string PickPackage(GameDatabase db, SquadTemplate tpl)
    {
        // 注意：只有 is trader=true 的模板才是商店（HasShop = IsTrader && Vendors.Count>0）。
        // 像「Holy Guards」兵营模板 is trader=false 但也带 vendors 列表（那是驻军装备清单），不能当商人。
        if (tpl.IsTrader)
        {
            return PkgMerchant;
        }
        int leaderCls = tpl.Leader.HasValue ? ClassOf(db, tpl.Leader.Value.Id) : -1;
        if (leaderCls == 3)
        {
            return PkgMerchant;
        }
        if (leaderCls == 1 || leaderCls == 2)
        {
            return PkgGuard;
        }
        bool anyGuard = false, anyTrader = false, anyFolk = false;
        foreach (RecordLink link in tpl.Squad)
        {
            int cls = ClassOf(db, link.Id);
            if (cls == 1 || cls == 2)
            {
                anyGuard = true;
            }
            else if (cls == 3)
            {
                anyTrader = true;
            }
            else if (cls >= 0)
            {
                anyFolk = true;
            }
        }
        if (anyTrader && !anyGuard && !anyFolk)
        {
            return PkgMerchant;
        }
        if (anyGuard && !anyFolk && !anyTrader)
        {
            return PkgGuard;
        }
        return PkgResident;
    }

    public static void CopyTemplates(ModDataContext ctx, GameDatabase db, ref int count)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void AddLinks(GameRecord? r, string list)
        {
            if (r == null)
            {
                return;
            }
            foreach (GameReference gr in r.GetReferences(list))
            {
                ids.Add(gr.TargetStringId);
            }
        }
        foreach (GameRecord town in db.OfType(FcsRecordType.Town))
        {
            AddLinks(town, "residents");
            AddLinks(town, "bar squads");
            AddLinks(town, "default resident");
            string? facId = town.FirstTarget("faction");
            if (!string.IsNullOrEmpty(facId))
            {
                GameRecord? fac = db.Find(facId);
                AddLinks(fac, "residents");
                AddLinks(fac, "bar squads");
                AddLinks(fac, "default resident");
            }
        }
        foreach (GameRecord fac in db.OfType(FcsRecordType.Faction))
        {
            AddLinks(fac, "residents");
            AddLinks(fac, "bar squads");
            AddLinks(fac, "default resident");
        }
        // housemates 模板闭包
        var queue = new Queue<string>(ids);
        var seen = new HashSet<string>(ids, StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            string id0 = queue.Dequeue();
            GameRecord? tr = db.Find(id0);
            if (tr == null || (tr.Type != FcsRecordType.SquadTemplate && tr.Type != FcsRecordType.UniqueSquadTemplate))
            {
                continue;
            }
            foreach (GameReference gr in tr.GetReferences("housemates"))
            {
                if (seen.Add(gr.TargetStringId))
                {
                    ids.Add(gr.TargetStringId);
                    queue.Enqueue(gr.TargetStringId);
                }
            }
        }

        int copied = 0, guard = 0, merchant = 0, resident = 0, skippedUnique = 0, skippedAnimal = 0, skippedOther = 0;
        foreach (string tid in ids.OrderBy(x => x, StringComparer.Ordinal))
        {
            GameRecord? tr = db.Find(tid);
            if (tr == null || tr.Type != FcsRecordType.SquadTemplate)
            {
                if (tr != null && tr.Type == FcsRecordType.UniqueSquadTemplate)
                {
                    skippedUnique++;
                }
                else
                {
                    skippedOther++;
                }
                continue;
            }
            string copyId = HouseData.TemplateCopyIdFor(tid);
            if (db.Find(copyId) != null)
            {
                continue;
            }
            SquadTemplate tpl = SquadTemplate.From(tr);
            if (tpl.IsUnique)
            {
                skippedUnique++;
                continue;
            }
            bool animal = (tpl.Leader.HasValue && IsAnimalRecord(db, tpl.Leader.Value.Id)) || tpl.Squad.Any(l => IsAnimalRecord(db, l.Id));
            if (animal)
            {
                skippedAnimal++;
                continue;
            }
            string pkg = PickPackage(db, tpl);
            FcsRecord copy = tr.ToFcsRecord();
            copy.StringId = copyId;
            copy.RecordType = FcsRecordType.SquadTemplate;
            copy.Name = tr.Name;
            copy.Flags = 0;
            copy.References["dialog squad"] = new List<FcsReference> { new FcsReference(pkg, 0, 0, 0) };
            copy.References["dialog leader"] = new List<FcsReference> { new FcsReference(pkg, 0, 0, 0) };
            ctx.Apply(copy);
            copied++;
            count++;
            if (pkg == PkgGuard)
            {
                guard++;
            }
            else if (pkg == PkgMerchant)
            {
                merchant++;
            }
            else
            {
                resident++;
            }
        }
        ctx.Log("dialogue: templates copied=" + copied + " (guard " + guard + ", merchant " + merchant + ", resident " + resident + "), skippedUnique=" + skippedUnique + ", skippedAnimal=" + skippedAnimal + ", skippedOther=" + skippedOther);
    }
}
