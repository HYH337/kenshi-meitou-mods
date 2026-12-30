#nullable enable
// 管理标签页：城镇列表（树形挂靠）、汇总条、筛选栏、右侧详情与税收/挂靠设置。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui.Kit;
using Meitou.Modding;
using Meitou.Simulation;

namespace KenshiHouse;

internal sealed partial class HouseUi
{
    private const string BlankFile = "blank.png";

    private volatile int _selectedSite = -1;
    private volatile int _filterLevel = -1;

    private static HousePanelState? FindPanel(MeitouHudContext ctx)
    {
        IReadOnlyList<object> extras = ctx.Snapshot.Extras;
        for (int i = 0; i < extras.Count; i++)
        {
            if (extras[i] is HousePanelState st)
            {
                return st;
            }
        }
        return null;
    }

    private static string LvText(int grade)
    {
        return grade switch
        {
            3 => "3级",
            2 => "2级",
            _ => "1级",
        };
    }

    private static bool MatchFilter(HouseTownView v, int filter)
    {
        if (filter == -1)
        {
            return true;
        }
        if (filter == -2)
        {
            return v.Tier >= 3;
        }
        return HouseLogic.GradeOf(v.Tier) == filter;
    }

    private static float LineH(float size, float s)
    {
        return size * s * 1.3f;
    }

    private static Vector4 WithAlpha(Vector4 c, float a)
    {
        return new Vector4(c.X, c.Y, c.Z, a);
    }

    public void DrawManage(MeitouHudContext ctx, IMeitouCanvas canvas, UiRect r, float s)
    {
        if (r.Width < 60f * s || r.Height < 80f * s)
        {
            return;
        }
        HousePanelState? state = FindPanel(ctx);
        IReadOnlyList<HouseTownView> towns = state?.Towns ?? Array.Empty<HouseTownView>();
        UiTokens t = canvas.Tokens;

        // ---- 顶部汇总条 ----
        float stripH = 54f * s;
        float gap = 8f * s;
        float cardW = MathF.Floor((r.Width - gap * 3f) / 4f);
        long moneyPerDay = 0;
        long goodsPerDay = 0;
        int pendingTotal = 0;
        foreach (HouseTownView tw in towns)
        {
            if (tw.TaxMode == 0)
            {
                moneyPerDay += tw.TaxMoneyPerDay;
            }
            else if (!string.IsNullOrEmpty(tw.GoodsItem))
            {
                foreach (HouseGoodView g in tw.Goods)
                {
                    if (g.ItemId == tw.GoodsItem)
                    {
                        goodsPerDay += g.PerDay;
                        break;
                    }
                }
            }
            pendingTotal += tw.PendingTotal;
        }
        DrawStatCard(canvas, new UiRect(r.X, r.Y, cardW, stripH), "已占领", towns.Count.ToString(CultureInfo.InvariantCulture), towns.Count > 0 ? t.PaperLight : t.GreyedBright, s);
        DrawStatCard(canvas, new UiRect(r.X + (cardW + gap), r.Y, cardW, stripH), "钱税 / 天", moneyPerDay > 0 ? "c." + moneyPerDay.ToString("N0", CultureInfo.InvariantCulture) : "-", moneyPerDay > 0 ? t.PaperLight : t.GreyedBright, s);
        DrawStatCard(canvas, new UiRect(r.X + (cardW + gap) * 2f, r.Y, cardW, stripH), "货物 / 天", goodsPerDay > 0 ? goodsPerDay.ToString("N0", CultureInfo.InvariantCulture) : "-", goodsPerDay > 0 ? t.Good : t.GreyedBright, s);
        DrawStatCard(canvas, new UiRect(r.X + (cardW + gap) * 3f, r.Y, cardW, stripH), "待配送货物", pendingTotal > 0 ? pendingTotal.ToString("N0", CultureInfo.InvariantCulture) : "-", pendingTotal > 0 ? t.BrassLight : t.GreyedBright, s);

        float y = r.Y + stripH + 10f * s;

        // ---- 筛选栏 ----
        float barH = 28f * s;
        float bx = r.X;
        int[] levels = { -1, 3, 2, 1, -2 };
        for (int i = 0; i < levels.Length; i++)
        {
            int lv = levels[i];
            int count = towns.Count(v => MatchFilter(v, lv));
            string filterName = lv == -1 ? "全部" : (lv == -2 ? "镇/要塞" : LvText(lv));
            string label = filterName + " (" + count.ToString(CultureInfo.InvariantCulture) + ")";
            float w = MathF.Max(72f * s, canvas.MeasureText(label, 11f, false) + 26f * s);
            if (canvas.Button("filter-" + lv, new UiRect(bx, y, w, barH), label, _filterLevel == lv))
            {
                _filterLevel = lv;
            }
            bx += w + 6f * s;
        }
        y += barH + 10f * s;

        // ---- 左右面板 ----
        float h = MathF.Max(60f * s, r.Y + r.Height - y);
        float paneGap = 12f * s;
        float listW = MathF.Round((r.Width - paneGap) * 0.59f);
        UiRect listR = new UiRect(r.X, y, listW, h);
        UiRect detailR = new UiRect(r.X + listW + paneGap, y, r.Width - listW - paneGap, h);
        DrawTownList(canvas, ctx, towns, listR, s);
        DrawTownDetail(canvas, ctx, towns, detailR, s);
    }

    private static void DrawStatCard(IMeitouCanvas canvas, UiRect r, string label, string value, Vector4 valueColour, float s)
    {
        UiTokens t = canvas.Tokens;
        canvas.Well(r, 5f);
        float pad = 12f * s;
        canvas.Text(canvas.FitText(label, r.Width - pad * 2f, 10f, true), r.X + pad, r.Y + 8f * s, 10f, t.BrassLight, true);
        float y2 = r.Y + r.Height - LineH(17f, s) - 8f * s;
        float valueSize = 17f;
        float valueY = MathF.Max(y2, r.Y + 8f * s + LineH(10f, s) + 2f * s);
        canvas.Text(canvas.FitText(value, r.Width - pad * 2f, valueSize, false), r.X + pad, valueY, valueSize, valueColour, false);
    }

    // ---------------------------------------------------------------- 左侧列表（树）

    private static int CompareTown(HouseTownView a, HouseTownView b)
    {
        int c = b.Tier.CompareTo(a.Tier);
        return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
    }

    private void DrawTownList(IMeitouCanvas canvas, MeitouHudContext ctx, IReadOnlyList<HouseTownView> all, UiRect wellR, float s)
    {
        UiTokens t = canvas.Tokens;
        List<HouseTownView> filtered = all.Where(x => MatchFilter(x, _filterLevel)).ToList();

        // 树形排序：父在前，子缩进
        var bySite = new Dictionary<int, HouseTownView>();
        foreach (HouseTownView tw in filtered)
        {
            bySite[tw.Site] = tw;
        }
        var children = new Dictionary<int, List<HouseTownView>>();
        var roots = new List<HouseTownView>();
        foreach (HouseTownView tw in filtered)
        {
            if (tw.Parent >= 0 && bySite.ContainsKey(tw.Parent) && tw.Parent != tw.Site)
            {
                if (!children.TryGetValue(tw.Parent, out List<HouseTownView>? list))
                {
                    list = new List<HouseTownView>();
                    children[tw.Parent] = list;
                }
                list.Add(tw);
            }
            else
            {
                roots.Add(tw);
            }
        }
        roots.Sort(CompareTown);
        foreach (List<HouseTownView> list in children.Values)
        {
            list.Sort(CompareTown);
        }
        var ordered = new List<(HouseTownView Town, int Depth)>();
        void Walk(HouseTownView tw, int depth)
        {
            ordered.Add((tw, depth));
            if (children.TryGetValue(tw.Site, out List<HouseTownView>? ch))
            {
                foreach (HouseTownView c in ch)
                {
                    Walk(c, depth + 1);
                }
            }
        }
        foreach (HouseTownView r0 in roots)
        {
            Walk(r0, 0);
        }

        float pad = 8f * s;
        UiRect inner = new UiRect(wellR.X + pad, wellR.Y + pad, wellR.Width - pad * 2f, MathF.Max(20f, wellR.Height - pad * 2f));

        if (ordered.Count == 0)
        {
            canvas.BeginScrollWell("towns", inner, inner.Height);
            string msg = all.Count == 0 ? "还没有占领任何城镇" : "没有符合筛选的城镇";
            string hint = all.Count == 0 ? "把一座 NPC 城镇里的卫兵/驻军全部杀死或关押，即可占领它。" : "";
            float mw = canvas.MeasureText(msg, 14f, false);
            canvas.Text(msg, inner.X + (inner.Width - mw) * 0.5f, inner.Y + inner.Height * 0.36f, 14f, t.BrassLight, false);
            if (hint.Length > 0)
            {
                string hf = canvas.FitText(hint, inner.Width - 30f * s, 11.5f, false);
                float hw = canvas.MeasureText(hf, 11.5f, false);
                canvas.Text(hf, inner.X + (inner.Width - hw) * 0.5f, inner.Y + inner.Height * 0.36f + 26f * s, 11.5f, t.GreyedBright, false);
            }
            canvas.EndScrollWell();
            return;
        }

        int sel = _selectedSite;
        if (!ordered.Any(o => o.Town.Site == sel))
        {
            sel = ordered[0].Town.Site;
            _selectedSite = sel;
        }
        float rowH = 52f * s;
        float rowGap = 4f * s;
        float contentH = ordered.Count * (rowH + rowGap) - rowGap + 4f * s;
        float offset = canvas.BeginScrollWell("towns", inner, contentH);
        for (int i = 0; i < ordered.Count; i++)
        {
            UiRect rowR = new UiRect(inner.X, inner.Y - offset + i * (rowH + rowGap), inner.Width, rowH);
            if (rowR.Y + rowR.Height < inner.Y - 1f || rowR.Y > inner.Y + inner.Height + 1f)
            {
                continue;
            }
            DrawTownRow(canvas, ctx, ordered[i].Town, ordered[i].Depth, rowR, i, ordered[i].Town.Site == sel, s);
        }
        canvas.EndScrollWell();
    }

    private void DrawTownRow(IMeitouCanvas canvas, MeitouHudContext ctx, HouseTownView tw, int depth, UiRect rowR, int index, bool selected, float s)
    {
        UiTokens t = canvas.Tokens;
        Vector4 fill = selected
            ? UiTokens.Rgba(52, 42, 32, 0.94f)
            : ((index & 1) == 1 ? UiTokens.Rgba(34, 29, 24, 0.78f) : UiTokens.Rgba(26, 22, 19, 0.74f));
        Vector4 rim = selected ? WithAlpha(t.BrassLight, 0.78f) : t.PlateRimSoft;
        canvas.Fill(rowR, fill, 3f * s, rim, 1f);
        if (canvas.ImageButton("row-" + tw.Site, rowR, BlankFile, false, null, null) == MeitouClick.Left)
        {
            _selectedSite = tw.Site;
        }

        float indent = 6f * s + depth * 22f * s;
        if (depth > 0)
        {
            canvas.Fill(
                new UiRect(rowR.X + indent - 12f * s, rowR.Y + rowR.Height * 0.5f, 8f * s, MathF.Max(1.5f, 1.5f * s)),
                WithAlpha(t.BrassLight, 0.55f),
                0f,
                null,
                1f);
        }

        // 等级/类型徽章：村1 村2 村3 镇1 镇2 镇3 / 据1 据2 据3 塞1 塞2 塞3
        string lv = HouseLogic.ShortTag(tw.Kind, tw.Tier);
        float lvW = canvas.MeasureText(lv, 10.5f, false);
        float badgeW = MathF.Max(30f * s, lvW + 14f * s);
        float badgeH = 20f * s;
        UiRect badge = new UiRect(rowR.X + indent, rowR.Y + (rowR.Height - badgeH) * 0.5f, badgeW, badgeH);
        canvas.Fill(badge, UiTokens.Rgba(24, 20, 17, 0.85f), 3f * s, WithAlpha(t.BrassLight, 0.85f), 1f);
        canvas.Text(lv, badge.X + (badge.Width - lvW) * 0.5f, badge.Y + (badge.Height - LineH(10.5f, s)) * 0.5f, 10.5f, t.PaperLight, false);

        // 名字 + 类型/原派系
        float textX = badge.X + badgeW + 10f * s;
        float taxW = MathF.Min(200f * s, rowR.Width * 0.34f);
        float nameMax = MathF.Max(40f * s, rowR.X + rowR.Width - taxW - textX - 6f * s);
        canvas.Text(canvas.FitText(tw.Name, nameMax, 12.5f, false), textX, rowR.Y + 8f * s, 12.5f, selected ? t.PaperLight : t.Main, false);
        string sub = HouseLogic.KindName(tw.Kind, tw.Tier) + " · 原派系：" + (tw.FactionName.Length > 0 ? tw.FactionName : "?");
        canvas.Text(canvas.FitText(sub, nameMax, 10.5f, false), textX, rowR.Y + 8f * s + LineH(12.5f, s) + 2f * s, 10.5f, t.GreyedBright, false);

        // 右侧：税收摘要
        string taxLine;
        Vector4 taxCol;
        if (tw.TaxMode == 0)
        {
            taxLine = "钱税 c." + tw.TaxMoneyPerDay.ToString("N0", CultureInfo.InvariantCulture) + "/天";
            taxCol = t.PaperLight;
        }
        else
        {
            string gname = tw.Goods.FirstOrDefault(g => g.ItemId == tw.GoodsItem)?.Name
                ?? (string.IsNullOrEmpty(tw.GoodsItem) ? "未选货物" : tw.GoodsItem);
            taxLine = "货物：" + gname;
            taxCol = tw.Goods.Count > 0 && !string.IsNullOrEmpty(tw.GoodsItem) ? t.Good : t.GreyedBright;
        }
        if (tw.PendingTotal > 0)
        {
            taxLine += " · 待" + tw.PendingTotal.ToString(CultureInfo.InvariantCulture);
        }
        string taxFit = canvas.FitText(taxLine, taxW - 10f * s, 11f, false);
        float taxFw = canvas.MeasureText(taxFit, 11f, false);
        canvas.Text(taxFit, rowR.X + rowR.Width - taxFw - 10f * s, rowR.Y + (rowR.Height - LineH(11f, s)) * 0.5f, 11f, taxCol, false);
    }

    // ---------------------------------------------------------------- 右侧详情

    private static float SectionTitle(IMeitouCanvas canvas, float x, float y, float w, string title, float s)
    {
        UiTokens t = canvas.Tokens;
        canvas.Text(title, x, y, 10.5f, t.BrassLight, true);
        y += LineH(10.5f, s) + 3f * s;
        canvas.Rule(x, y, w, true);
        return y + 6f * s;
    }

    private static float KeyRow(IMeitouCanvas canvas, float x, float y, float w, string label, string value, float s, Vector4? valueColour = null)
    {
        float rowH = 22f * s;
        canvas.KeyValue(new UiRect(x, y, w, rowH), label, value, valueColour, 11.5f, null);
        return y + rowH;
    }

    private static string PendingText(HouseTownView tw)
    {
        var parts = new List<string>();
        foreach ((string item, int count) in tw.PendingGoods)
        {
            string name = tw.Goods.FirstOrDefault(g => g.ItemId == item)?.Name ?? item;
            parts.Add(name + " x" + count.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join("，", parts);
    }

    private static float EstimateDetail(HouseTownView? tw, IReadOnlyList<HouseTownView> towns, float s)
    {
        float rowH = 22f * s;
        float btnH = 26f * s;
        float h = 62f * s + 10f * s;          // 头部卡片
        h += 24f * s + rowH * 7 + 6f * s;     // 基本信息（类型/等级/原派系/坐标/状态/结算/待配送）
        h += 24f * s + rowH * 3 + btnH + 12f * s; // 人口与升级（人口/人口要求/建筑要求 + 按钮）
        h += 24f * s + btnH + 6f * s;         // 税收：方式按钮
        if (tw != null && tw.TaxMode == 1)
        {
            h += 18f * s;
            if (tw.Goods.Count > 0)
            {
                h += ((tw.Goods.Count + 1) / 2) * (btnH + 4f * s) + 2f * s;
            }
        }
        else
        {
            h += 18f * s;
        }
        h += 6f * s;
        h += 24f * s + rowH + btnH + 6f * s;  // 挂靠
        if (tw != null)
        {
            int parents = towns.Count(p => p.Site != tw.Site && p.Tier > tw.Tier);
            if (parents > 0)
            {
                h += 18f * s + ((parents + 1) / 2) * (btnH + 4f * s);
            }
        }
        h += 10f * s;
        h += 24f * s + rowH + btnH + 6f * s;  // 建筑修复
        h += 24f * s + 18f * s + 8f * s;      // 预留
        return h + 16f * s;
    }

    private void DrawTownDetail(IMeitouCanvas canvas, MeitouHudContext ctx, IReadOnlyList<HouseTownView> towns, UiRect wellR, float s)
    {
        UiTokens t = canvas.Tokens;
        HouseTownView? tw = towns.FirstOrDefault(x => x.Site == _selectedSite);
        if (tw == null && towns.Count > 0)
        {
            tw = towns[0];
        }
        float pad = 8f * s;
        UiRect inner = new UiRect(wellR.X + pad, wellR.Y + pad, wellR.Width - pad * 2f, MathF.Max(20f, wellR.Height - pad * 2f));
        float contentH = EstimateDetail(tw, towns, s);
        float offset = canvas.BeginScrollWell("detail", inner, contentH);

        float x = inner.X;
        float w = inner.Width - 10f * s;
        float y = inner.Y - offset;

        if (tw == null)
        {
            canvas.Text("选择左侧的城镇查看详情并设置税收。", x, inner.Y + 12f * s, 12f, t.GreyedBright, false);
            canvas.EndScrollWell();
            return;
        }

        // ---- 头部卡片 ----
        float headH = 62f * s;
        UiRect headR = new UiRect(x, y, w, headH);
        canvas.PaperCard(headR, 4f);
        canvas.Text(canvas.FitText(tw.Name, w - 24f * s, 15.5f, false), headR.X + 12f * s, headR.Y + 10f * s, 15.5f, t.Secondary, false);
        string sub = HouseLogic.KindName(tw.Kind, tw.Tier) + " " + HouseLogic.GradeOf(tw.Tier) + "级 · 原派系 " + (tw.FactionName.Length > 0 ? tw.FactionName : "?")
            + (tw.Switched ? " · 已归入你的派系" : " · 尚未切换");
        canvas.Text(canvas.FitText(sub, w - 24f * s, 11f, false), headR.X + 12f * s, headR.Y + 10f * s + LineH(15.5f, s) + 3f * s, 11f, t.Title, false);
        y = headR.Y + headH + 10f * s;

        float btnH = 26f * s;

        // ---- 基本信息 ----
        y = SectionTitle(canvas, x, y, w, "基本信息", s);
        y = KeyRow(canvas, x, y, w, "类型", HouseLogic.KindName(tw.Kind, tw.Tier), s, t.PaperLight);
        y = KeyRow(canvas, x, y, w, "等级", LvText(HouseLogic.GradeOf(tw.Tier)) + "（最高 3 级）", s, t.PaperLight);
        y = KeyRow(canvas, x, y, w, "原派系", tw.FactionName.Length > 0 ? tw.FactionName : "-", s, t.Main);
        y = KeyRow(canvas, x, y, w, "坐标", ((int)tw.X).ToString(CultureInfo.InvariantCulture) + ", " + ((int)tw.Z).ToString(CultureInfo.InvariantCulture), s, t.Main);
        string status = tw.Switched
            ? (tw.Respawned ? "已占领 · 已切换 · 城镇居民已就位" : "已占领 · 已切换")
            : "已占领 · 等你离开城镇后切换归属";
        y = KeyRow(canvas, x, y, w, "城镇状态", status, s, tw.Switched ? t.Good : t.BrassLight);
        y = KeyRow(canvas, x, y, w, "下次结算", tw.NextTaxHours.ToString("0.0", CultureInfo.InvariantCulture) + " 小时后", s, t.Main);
        y = KeyRow(canvas, x, y, w, "待配送货物", tw.PendingTotal > 0 ? PendingText(tw) : "无", s, tw.PendingTotal > 0 ? t.BrassLight : t.GreyedBright);
        y += 6f * s;

        // ---- 人口与升级 ----
        y = SectionTitle(canvas, x, y, w, "人口与升级", s);
        double cap0 = tw.PopCap;
        bool popFull = tw.Pop >= cap0 - 0.001;
        string popTxt = tw.Pop.ToString("0") + " / " + tw.PopCap.ToString(CultureInfo.InvariantCulture) + " 床位（+" + HouseLogic.PopPerDay(tw.Tier).ToString("0.#", CultureInfo.InvariantCulture) + "/天）";
        y = KeyRow(canvas, x, y, w, "人口", popTxt, s, popFull ? t.BrassLight : t.Main);
        bool popReqOk = tw.Tier >= HouseLogic.TierMax || tw.Pop >= tw.ReqPop - 0.001;
        if (tw.Tier < HouseLogic.TierMax)
        {
            y = KeyRow(canvas, x, y, w, "人口要求", "≥ " + tw.ReqPop.ToString(CultureInfo.InvariantCulture) + "（当前 " + tw.Pop.ToString("0") + "）", s, popReqOk ? t.Good : t.BadBright);
        }
        (int rqH, int rqT, int rqG, int rqR) = HouseLogic.RequirementFor(tw.Tier);
        bool buildingsOk = tw.Houses >= rqH && tw.Turrets >= rqT && tw.Gates >= rqG && tw.Research >= rqR;
        if (tw.Tier < HouseLogic.TierMax)
        {
            var reqParts = new List<string>();
            if (rqH > 0)
            {
                reqParts.Add("房屋 " + tw.Houses.ToString(CultureInfo.InvariantCulture) + "/" + rqH.ToString(CultureInfo.InvariantCulture));
            }
            if (rqT > 0)
            {
                reqParts.Add("炮塔 " + tw.Turrets.ToString(CultureInfo.InvariantCulture) + "/" + rqT.ToString(CultureInfo.InvariantCulture));
            }
            if (rqG > 0)
            {
                reqParts.Add("城门 " + tw.Gates.ToString(CultureInfo.InvariantCulture) + "/" + rqG.ToString(CultureInfo.InvariantCulture));
            }
            if (rqR > 0)
            {
                reqParts.Add("研究 " + tw.Research.ToString(CultureInfo.InvariantCulture) + "/" + rqR.ToString(CultureInfo.InvariantCulture));
            }
            y = KeyRow(canvas, x, y, w, "建筑要求", string.Join(" · ", reqParts), s, buildingsOk ? t.Good : t.BadBright);
        }
        string upCaption;
        bool canUp = tw.Tier < HouseLogic.TierMax && tw.Switched && popReqOk && buildingsOk;
        if (tw.Tier >= HouseLogic.TierMax)
        {
            upCaption = "已是最高等级（" + HouseLogic.KindName(tw.Kind, tw.Tier) + " 3级）";
        }
        else if (!tw.Switched)
        {
            upCaption = "城镇切换后可升级";
        }
        else
        {
            upCaption = "升级到 " + HouseLogic.KindName(tw.Kind, tw.Tier + 1) + " " + HouseLogic.GradeOf(tw.Tier + 1) + "级（c." + tw.UpgradeCost.ToString("N0", CultureInfo.InvariantCulture) + "）";
        }
        if (canvas.Button("upgrade-town", new UiRect(x, y, w, btnH), upCaption, canUp, false, !canUp))
        {
            ctx.Enqueue(new HouseUpgradeCommand(tw.Site) { Tick = ctx.Snapshot.Tick });
        }
        y += btnH + 6f * s + 6f * s;

        // ---- 税收 ----
        y = SectionTitle(canvas, x, y, w, "税收", s);
        float half = (w - 6f * s) / 2f;
        if (canvas.Button("tax-money", new UiRect(x, y, half, btnH), "用钱交税 · c." + tw.TaxMoneyPerDay.ToString("N0", CultureInfo.InvariantCulture) + "/天", tw.TaxMode == 0))
        {
            ctx.Enqueue(new HouseTaxCommand(tw.Site, 0, tw.GoodsItem) { Tick = ctx.Snapshot.Tick });
        }
        string goodsFirst = tw.Goods.Count > 0 ? tw.Goods[0].ItemId : "";
        if (canvas.Button("tax-goods", new UiRect(x + half + 6f * s, y, half, btnH), "用货物交税", tw.TaxMode == 1, false, tw.Goods.Count == 0))
        {
            ctx.Enqueue(new HouseTaxCommand(tw.Site, 1, string.IsNullOrEmpty(tw.GoodsItem) ? goodsFirst : tw.GoodsItem) { Tick = ctx.Snapshot.Tick });
        }
        y += btnH + 6f * s;
        if (tw.TaxMode == 1)
        {
            if (tw.Goods.Count == 0)
            {
                canvas.Text("这座城镇没有生产建筑，无法用货物交税。", x, y, 11f, t.GreyedBright, false);
                y += LineH(11f, s) + 4f * s;
            }
            else
            {
                canvas.Text("选择税物（按当地生产建筑）：", x, y, 11f, t.GreyedBright, false);
                y += LineH(11f, s) + 4f * s;
                float gw = (w - 6f * s) / 2f;
                for (int i = 0; i < tw.Goods.Count; i++)
                {
                    HouseGoodView g = tw.Goods[i];
                    float gx = x + (i % 2) * (gw + 6f * s);
                    float gy = y + (i / 2) * (btnH + 4f * s);
                    if (canvas.Button("good-" + i, new UiRect(gx, gy, gw, btnH), g.Name + " x" + g.PerDay.ToString(CultureInfo.InvariantCulture) + "/天", tw.GoodsItem == g.ItemId))
                    {
                        ctx.Enqueue(new HouseTaxCommand(tw.Site, 1, g.ItemId) { Tick = ctx.Snapshot.Tick });
                    }
                }
                y += ((tw.Goods.Count + 1) / 2) * (btnH + 4f * s) + 2f * s;
            }
        }
        else
        {
            canvas.Text("每天结算一次：钱税直接加到你的猫咪。", x, y, 11f, t.GreyedBright, false);
            y += LineH(11f, s) + 4f * s;
        }
        y += 6f * s;

        // ---- 挂靠 ----
        y = SectionTitle(canvas, x, y, w, "挂靠关系", s);
        HouseTownView? curParent = tw.Parent >= 0 ? towns.FirstOrDefault(p => p.Site == tw.Parent) : null;
        string rel;
        if (curParent != null)
        {
            rel = (tw.ManualParent >= 0 ? "手动挂靠 → " : "自动挂靠 → ") + curParent.Name + "（" + HouseLogic.KindName(curParent.Kind, curParent.Tier) + " " + HouseLogic.GradeOf(curParent.Tier) + "级）";
        }
        else
        {
            rel = "独立据点（未挂靠）";
        }
        y = KeyRow(canvas, x, y, w, "当前从属", rel, s, t.PaperLight);
        float third = (w - 12f * s) / 3f;
        if (canvas.Button("attach-auto", new UiRect(x, y, third, btnH), "自动挂靠", tw.ManualParent == -1))
        {
            ctx.Enqueue(new HouseAttachCommand(tw.Site, -1) { Tick = ctx.Snapshot.Tick });
        }
        if (canvas.Button("attach-none", new UiRect(x + third + 6f * s, y, third, btnH), "解除挂靠", tw.ManualParent == -2))
        {
            ctx.Enqueue(new HouseAttachCommand(tw.Site, -2) { Tick = ctx.Snapshot.Tick });
        }
        y += btnH + 6f * s;
        var parents = new List<HouseTownView>();
        foreach (HouseTownView p in towns)
        {
            if (p.Site != tw.Site && p.Tier > tw.Tier)
            {
                parents.Add(p);
            }
        }
        if (parents.Count > 0)
        {
            canvas.Text("可挂到（等级更高的已占领城镇）：", x, y, 11f, t.GreyedBright, false);
            y += LineH(11f, s) + 4f * s;
            float pw = (w - 6f * s) / 2f;
            for (int i = 0; i < parents.Count; i++)
            {
                HouseTownView p = parents[i];
                float px = x + (i % 2) * (pw + 6f * s);
                float py = y + (i / 2) * (btnH + 4f * s);
                if (canvas.Button("parent-" + p.Site, new UiRect(px, py, pw, btnH), "挂到 " + p.Name, tw.ManualParent == p.Site))
                {
                    ctx.Enqueue(new HouseAttachCommand(tw.Site, p.Site) { Tick = ctx.Snapshot.Tick });
                }
            }
            y += ((parents.Count + 1) / 2) * (btnH + 4f * s);
        }
        y += 10f * s;

        // ---- 建筑修复 ----
        y = SectionTitle(canvas, x, y, w, "建筑修复", s);
        y = KeyRow(canvas, x, y, w, "破损建筑", tw.RuinedBuildings > 0 ? tw.RuinedBuildings.ToString(CultureInfo.InvariantCulture) + " 栋" : "无", s, tw.RuinedBuildings > 0 ? t.BadBright : t.GreyedBright);
        if (canvas.Button("repair-town", new UiRect(x, y, w, btnH), tw.RuinedBuildings > 0 ? "修复破损建筑（c." + tw.RepairCost.ToString("N0", CultureInfo.InvariantCulture) + "）" : "没有需要修复的建筑", tw.RuinedBuildings == 0, false, tw.RuinedBuildings == 0))
        {
            ctx.Enqueue(new HouseRepairCommand(tw.Site) { Tick = ctx.Snapshot.Tick });
        }
        y += btnH + 6f * s + 10f * s;

        // ---- 预留 ----
        y = SectionTitle(canvas, x, y, w, "更多功能（预留）", s);
        canvas.Text("驻军管理、城镇重建、收税队伍设置等将在后续版本加入。", x, y, 11f, t.GreyedBright, false);
        y += LineH(11f, s) + 8f * s;
        _ = y;

        canvas.EndScrollWell();
    }

    // ---------------------------------------------------------------- 占领弹窗（进入破损聚落范围）

    public Vector2? MeasurePrompt(MeitouHudContext ctx)
    {
        return FindPanel(ctx)?.Prompt != null ? new Vector2(460f, 200f) : null;
    }

    public void DrawPrompt(MeitouHudContext ctx, IMeitouCanvas canvas, UiRect rect)
    {
        HousePromptView? prompt = FindPanel(ctx)?.Prompt;
        if (prompt == null)
        {
            return;
        }
        float s = canvas.Scale;
        UiTokens t = canvas.Tokens;
        UiRect head = new UiRect(rect.X + 10f * s, rect.Y + 8f * s, rect.Width - 20f * s, 34f * s);
        canvas.PaperCard(head, 4f);
        canvas.Text("占领", head.X + 14f * s, head.Y + (head.Height - LineH(15f, s)) * 0.5f, 15f, t.Secondary, true);
        string close = "x";
        float xw = 24f * s;
        UiRect xR = new UiRect(head.X + head.Width - xw - 6f * s, head.Y + (head.Height - xw) * 0.5f, xw, xw);
        if (canvas.Button("prompt-close", xR, close))
        {
            ctx.Enqueue(new HouseDeclineCommand(prompt.Site) { Tick = ctx.Snapshot.Tick });
        }
        float pad = 18f * s;
        float x = rect.X + pad;
        float w = rect.Width - pad * 2f;
        float y = head.Y + head.Height + 12f * s;
        canvas.Text(canvas.FitText(prompt.Name + "（" + prompt.TypeLabel + "）", w, 14.5f, false), x, y, 14.5f, t.PaperLight, false);
        y += LineH(14.5f, s) + 6f * s;
        canvas.Text(canvas.FitText("这座破损的聚落已经无人把守，是否占领这里？", w, 11.5f, false), x, y, 11.5f, t.Main, false);
        y += LineH(11.5f, s) + 4f * s;
        string info = prompt.RuinedBuildings > 0
            ? "破损建筑 " + prompt.RuinedBuildings.ToString(CultureInfo.InvariantCulture) + " 栋（全部修复约 c." + prompt.RepairCost.ToString("N0", CultureInfo.InvariantCulture) + "）"
            : "没有破损建筑";
        canvas.Text(canvas.FitText(info, w, 11f, false), x, y, 11f, t.BrassLight, false);
        float btnH = 28f * s;
        float half = (w - 8f * s) / 2f;
        float by = rect.Y + rect.Height - btnH - 16f * s;
        if (canvas.Button("prompt-occupy", new UiRect(x, by, half, btnH), "占领", true))
        {
            ctx.Enqueue(new HouseOccupyCommand(prompt.Site) { Tick = ctx.Snapshot.Tick });
        }
        if (canvas.Button("prompt-decline", new UiRect(x + half + 8f * s, by, half, btnH), "暂不"))
        {
            ctx.Enqueue(new HouseDeclineCommand(prompt.Site) { Tick = ctx.Snapshot.Tick });
        }
    }
}
