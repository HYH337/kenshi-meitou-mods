#nullable enable
// KenshiHouse 数据阶段：城镇居民派系、NPC 城镇的玩家派系变体、收税箱建筑与解锁。
using System;
using System.Collections.Generic;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Modding;

namespace KenshiHouse;

internal static class HouseData
{
    public const string PlayerFactionId = "204-gamedata.base";
    public const string TownsfolkFactionId = "KenshiHouse_Townsfolk";
    public const string TownsfolkFactionName = "城镇居民";
    public const string TaxBoxRecordId = "KenshiHouse_TaxBox";
    public const string TaxBoxName = "收税箱";
    public const string TaxBoxSourceRecordId = "3466-otto.mod"; // 金属箱（铁箱子）模型
    private const string VariantPrefix = "KenshiHouse_v1_";
    private const string StorageResearchId = "1886-gamedata.base"; // 物品贮藏技术

    // 城镇居民的交谈事件号。引擎解析对话包时事件号只接受 1..75 且 !=100；
    // 不用事件 1：有事件 1 根的 NPC 会被引擎标成“可对话”（悬停/Alt 黄色高亮、左键直接对话、右键原版“对话/交易”项）。
    // 63 在 1..75 内，且引擎不会自动触发（不是视线/遇敌/犯罪等事件号），交谈只从本 mod 的右键「对话」进入。
    public const int TalkEvent = 63;

    public static string VariantIdFor(string townRecordId)
    {
        return VariantPrefix + townRecordId;
    }

    // 城镇居民对话用的小队模板副本：KHtpl_<原模板id>
    public static string TemplateCopyIdFor(string templateId)
    {
        return "KHtpl_" + templateId;
    }

    public static bool IsCapturableTownRecord(GameDatabase db, GameRecord r)
    {
        if (r.Type != FcsRecordType.Town)
        {
            return false;
        }
        TownType type = (TownType)r.GetInt("type", (int)TownType.Null);
        switch (type)
        {
            case TownType.Outpost:
            case TownType.Town:
            case TownType.Village:
            case TownType.SlaveCamp:
            case TownType.Military:
            case TownType.Prison:
                break;
            default:
                return false;
        }
        return RealNpcFaction(db, r);
    }

    // 生成“玩家派系版本”变体的范围：可战斗占领的城镇 + 破损(废墟)地点（占领废墟用）。
    public static bool CanVariantTownRecord(GameDatabase db, GameRecord r)
    {
        if (r.Type != FcsRecordType.Town)
        {
            return false;
        }
        TownType type = (TownType)r.GetInt("type", (int)TownType.Null);
        switch (type)
        {
            case TownType.Outpost:
            case TownType.Town:
            case TownType.Village:
            case TownType.SlaveCamp:
            case TownType.Military:
            case TownType.Prison:
            case TownType.Ruins:
            case TownType.PointOfInterest:
                break;
            default:
                return false;
        }
        return RealNpcFaction(db, r);
    }

    private static bool RealNpcFaction(GameDatabase db, GameRecord r)
    {
        string? factionId = r.FirstTarget("faction");
        if (string.IsNullOrEmpty(factionId) || factionId == PlayerFactionId)
        {
            return false;
        }
        GameRecord? faction = db.Find(factionId);
        if (faction == null || faction.Type != FcsRecordType.Faction || faction.GetBool("not real"))
        {
            return false;
        }
        return true;
    }

    public static void EditData(ModDataContext ctx)
    {
        GameDatabase db = ctx.Data;
        int count = 0;

        // ---- 1. 城镇居民派系（与玩家结盟的 NPC 派系） ----
        FcsRecord folk = ctx.Add(TownsfolkFactionId, FcsRecordType.Faction, TownsfolkFactionName);
        folk.Ints["default relation"] = 0;
        folk.Ints["fundamental type"] = (int)FundamentalType.Civilian;
        folk.Ints["max prosperity"] = 1000;
        folk.Bools["not real"] = false;
        folk.Bools["anti slavery"] = false;
        folk.Bools["heals strangers"] = false;
        folk.Floats["trustworthy"] = 0.5f;
        folk.References["relations"] = new List<FcsReference>
        {
            new FcsReference(PlayerFactionId, 100, 0, 0),
        };
        count++;

        // ---- 2. 每个可占领 NPC 城镇生成一个「玩家派系版本」Town 变体 ----
        foreach (GameRecord town in db.OfType(FcsRecordType.Town))
        {
            if (!CanVariantTownRecord(db, town))
            {
                continue;
            }
            FcsRecord variant = town.ToFcsRecord();
            variant.StringId = VariantIdFor(town.StringId);
            variant.RecordType = FcsRecordType.Town;
            variant.Name = town.Name;
            variant.Flags = 0;
            // 占领后统一变成你的聚落：原生废墟/兴趣点类型的记录改成 Outpost（据点）图标
            TownType townType = (TownType)town.GetInt("type", (int)TownType.Null);
            if (townType == TownType.Ruins || townType == TownType.PointOfInterest)
            {
                variant.Ints["type"] = (int)TownType.Outpost;
            }
            // 变体只表达“城镇归玩家派系”：派系改为玩家，清空会触发引擎刷 NPC 的居民/酒吧/游荡列表
            // （城镇居民由本 mod 自己生成），并清掉剧情覆盖链。
            variant.References["faction"] = new List<FcsReference>
            {
                new FcsReference(PlayerFactionId, 0, 0, 0),
            };
            variant.References["residents"] = new List<FcsReference>();
            variant.References["bar squads"] = new List<FcsReference>();
            variant.References["roaming squads"] = new List<FcsReference>();
            variant.References["default resident"] = new List<FcsReference>();
            variant.References["override town"] = new List<FcsReference>();
            variant.References["world state"] = new List<FcsReference>();
            ctx.Apply(variant);
            count++;
        }

        // ---- 3. 收税箱建筑：复制「金属箱（铁箱子）」记录，改名并去掉锁 ----
        GameRecord? boxSource = db.Find(TaxBoxSourceRecordId);
        if (boxSource == null)
        {
            ctx.LogError("tax box source building not found: " + TaxBoxSourceRecordId);
        }
        else
        {
            FcsRecord box = boxSource.ToFcsRecord();
            box.StringId = TaxBoxRecordId;
            box.RecordType = FcsRecordType.Building;
            box.Name = TaxBoxName;
            box.Flags = 0;
            box.Bools["has lock"] = false;
            box.Ints["lock level bonus"] = 0;
            // 建造菜单按 building group 分组（同组显示为可切换的变体）；基础记录会被其它 mod 设成和铁箱子同组，改为自己的分组单独列出
            box.Strings["building group"] = TaxBoxName;
            box.Strings["Description"] = "收税箱：被占领城镇的收税队伍会把货物送到这里。";
            ctx.Apply(box);
            count++;

            // 让它跟着「物品贮藏技术」一起解锁（和铁箱子同一档）
            GameRecord? research = db.Find(StorageResearchId);
            if (research != null && research.Type == FcsRecordType.Research)
            {
                FcsRecord edit = ctx.Edit(StorageResearchId);
                if (!edit.References.TryGetValue("enable buildings", out List<FcsReference>? list))
                {
                    list = new List<FcsReference>();
                    edit.References["enable buildings"] = list;
                }
                list.RemoveAll(x => x.TargetStringId == TaxBoxRecordId);
                list.Add(new FcsReference(TaxBoxRecordId, 0, 0, 0));
                count++;
            }
            else
            {
                ctx.LogError("storage research not found: " + StorageResearchId);
            }
        }

        // ---- 4. 城镇居民专属对话 + 挂对话包的模板副本 ----
        HouseDialogue.Build(ctx, ref count);
        HouseDialogue.CopyTemplates(ctx, db, ref count);

        ctx.Log("data phase: " + count + " record(s) changed (townsfolk faction, town variants, tax box, dialogue)");
    }
}
