#nullable enable
// KenshiHouse — Meitou (Kenshi Newland) code mod.
// 右上角 Feedback 按钮下面加一个像建造按钮的方形房子图标按钮；
// 点击打开与「小队」(SQD) 概览窗口同样式的窗口，顶部标签为 管理 / 军队 / 规则，内容暂空。
using System;
using System.Collections.Generic;
using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Game.Ui.Hud;
using Meitou.Game.Ui.Kit;
using Meitou.Modding;
using Meitou.Simulation;

namespace KenshiHouse;

public sealed class HouseMod : IMod, IModDataPhase
{
    public const string ModId = "KenshiHouse";

    // 收税队伍行走到收税箱用的自定义任务行（>= 1000）
    public const TaskType CaravanRowType = (TaskType)1100;

    public void EditData(ModDataContext context)
    {
        HouseData.EditData(context);
    }

    private static ModInterface? s_interface;

    public void Initialize(ModContext context)
    {
        HouseUi ui = new HouseUi();
        s_interface = context.Interface;

        // 右上角按钮：逻辑 50×38（1080p 下像素 55.5×42.2，与建造按钮同尺寸）。
        // 位置对齐 Feedback 按钮：右边缘差 8*uiScale，顶部 = 8*uiScale(反馈 y) + 36*uiScale(反馈高) + 6*uiScale(间距)；
        // 1080p 下 baseScale = 1.11*uiScale，所以逻辑偏移 = 像素 / 1.11。
        context.MeitouUi.AddHudDock(
            "house-button",
            new MeitouDockOptions("管理", 50f, 38f, HudAnchor.TopRight, -7.21f, 45.05f)
            {
                Bare = () => true,
            },
            ui.DrawButton);

        // 窗口：与概览窗口同尺寸（1160×854 逻辑），居中，关闭时不占位。
        context.MeitouUi.AddHudDock(
            "house-window",
            new MeitouDockOptions("管理", HouseUi.WindowWidth, HouseUi.WindowHeight, HudAnchor.TopCenter, 0f, 20f)
            {
                Measure = ui.MeasureWindow,
                Placeholder = () => new Vector2(HouseUi.WindowWidth, HouseUi.WindowHeight),
            },
            ui.DrawWindow);

        // 破损聚落弹窗（进入范围显示，仅在有提示时占位）
        context.MeitouUi.AddHudDock(
            "house-prompt",
            new MeitouDockOptions("占领", 460f, 200f, HudAnchor.TopCenter, 0f, 360f)
            {
                Measure = ui.MeasurePrompt,
                Placeholder = () => new Vector2(460f, 200f),
            },
            ui.DrawPrompt);

        context.AddUi(new HouseUiExtension(ui));

        context.AddGoalType(CaravanRowType, "Tax caravan move");
        context.RegisterSnapshotExtra<HousePanelState>("house", new HousePanelCodec());
        context.AddSystem("house", _ => new HouseSystem(context.Population, context.Log, context.Enqueue), SystemAnchor.End);

        context.AddConsoleCommand(
            "kenshi-house",
            "kenshi-house [open|close|toggle|tab <1-3>|near|towns|settle]",
            "打开/关闭房屋窗口、切换标签；near=最近城镇的占领信息，towns=已占领城镇列表",
            args => ConsoleCommand(ui, args));

        context.Log("KenshiHouse loaded: 房屋按钮（右上角）+ 管理/军队/规则 窗口");
    }

    private static string ConsoleCommand(HouseUi ui, ConsoleCommandContext context)
    {
        if (context.Arguments.Count == 0)
        {
            return ui.Describe();
        }
        string verb = context.Arguments[0].Trim().ToLowerInvariant();
        switch (verb)
        {
            case "open":
                ui.SetOpen(true);
                break;
            case "close":
                ui.SetOpen(false);
                break;
            case "toggle":
                ui.SetOpen(!ui.IsOpen);
                break;
            case "tab":
                if (context.Arguments.Count < 2 || !int.TryParse(context.Arguments[1], out int index) || index < 1 || index > HouseUi.TabCount)
                {
                    return "usage: kenshi-house tab <1-3>";
                }
                ui.SelectTab(index - 1);
                break;
            case "map":
                return s_interface?.OpenScreen(ModScreen.Overview) == true ? "overview opened" : "open failed";
            case "near":
            case "towns":
            case "settle":
                return HouseSystem.Current?.DebugRequest(verb) ?? "no world";
            case "dbg":
            {
                string rest = "";
                for (int i = 1; i < context.Arguments.Count; i++)
                {
                    rest += (i > 1 ? ":" : "") + context.Arguments[i];
                }
                return HouseSystem.Current?.DebugRequest(rest) ?? "no world";
            }
            default:
                return "usage: kenshi-house [open|close|toggle|tab <1-3>|near|towns]";
        }
        return ui.Describe();
    }
}

internal sealed partial class HouseUi
{
    public const float WindowWidth = 1160f;
    public const float WindowHeight = 854f;

    private static readonly string[] Tabs = { "管理", "军队", "规则" };
    public static int TabCount => Tabs.Length;

    private const string IconFile = "house.png";
    private const string Tooltip = "管理";

    private volatile bool _open;
    private volatile int _tab;
    private volatile int _townsfolkFaction = -1;
    private volatile Dictionary<int, string> _mapGroups = new Dictionary<int, string>();
    private volatile Dictionary<string, int> _paySites = new Dictionary<string, int>();

    public bool IsOpen => _open;

    private void RefreshMapCache(IReadOnlyList<object> extras)
    {
        for (int i = 0; i < extras.Count; i++)
        {
            if (extras[i] is HousePanelState st)
            {
                var map = new Dictionary<int, string>();
                foreach (HouseTownView tw in st.Towns)
                {
                    map[tw.Site] = MapGroupOf(tw);
                }
                _mapGroups = map;
                var pay = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (HousePaySiteView ps in st.PaySites)
                {
                    pay[ps.Id] = ps.Cost;
                }
                _paySites = pay;
                return;
            }
        }
    }

    private static string MapGroupOf(HouseTownView tw)
    {
        // 村 = 单独风暴屋(Village)；镇 = 风暴屋+望楼(Town)；军事据点/要塞 = 望楼(Outpost)
        if (tw.Kind == 1)
        {
            return "Outpost";
        }
        return tw.Tier >= 3 ? "Town" : "Village";
    }

    // 地图标记过滤：隐藏引擎对已占领城镇的原标记（× / 引擎等级图标），改为 MapMarkers 自绘
    public Vector4? MapMarkerFilter(UiMapMarkerAsk ask)
    {
        if (ask.Kind == UiMapMarkerKind.Place && ask.Name.StartsWith("map-town-", StringComparison.Ordinal)
            && int.TryParse(ask.Name.AsSpan("map-town-".Length), out int site) && _mapGroups.ContainsKey(site))
        {
            return null;
        }
        return ask.Colour;
    }

    // 自绘地图标记：图标只跟类型/阶段走（Village / Town / Outpost）
    public IEnumerable<UiMapMarker> MapMarkers(UiMapContext ctx)
    {
        IReadOnlyList<object> extras = ctx.Snapshot.Extras;
        HousePanelState? panel = null;
        for (int i = 0; i < extras.Count; i++)
        {
            if (extras[i] is HousePanelState st)
            {
                panel = st;
                break;
            }
        }
        if (panel == null)
        {
            yield break;
        }
        RefreshMapCache(extras);
        // 玩家派系色 = WorldMap.PlayerColour = Rgb(9293311) = (141,205,255)
        Vector4 colour = new Vector4(141f / 255f, 205f / 255f, 1f, 1f);
        foreach (HouseTownView tw in panel.Towns)
        {
            string upText = tw.Tier >= HouseLogic.TierMax
                ? "已满级"
                : "c." + tw.UpgradeCost.ToString() + "（需人口≥" + tw.ReqPop.ToString() + "、建筑达标）";
            string taxText;
            if (tw.TaxMode == 0)
            {
                taxText = "钱税 c." + tw.TaxMoneyPerDay.ToString() + "/天";
            }
            else
            {
                string gname = "";
                for (int gi = 0; gi < tw.Goods.Count; gi++)
                {
                    if (tw.Goods[gi].ItemId == tw.GoodsItem)
                    {
                        gname = tw.Goods[gi].Name;
                        break;
                    }
                }
                taxText = "货物税" + (gname.Length > 0 ? "：" + gname : "");
            }
            string tip = "#492620" + tw.Name
                + "\n类型:\t" + HouseLogic.KindName(tw.Kind, tw.Tier)
                + "\n等级:\t" + HouseLogic.GradeOf(tw.Tier) + "级"
                + "\n最大居民数:\t" + tw.Pop.ToString("0") + " / " + tw.PopCap.ToString()
                + "\n实际居民数:\t" + tw.ActualResidents.ToString()
                + "\n移动人口:\t" + tw.MovingCurrent.ToString() + " / " + tw.MovingDesired.ToString()
                + "\n移动人口数量:\t" + tw.MovingPopulation.ToString()
                + "\n帮派:\t" + tw.OwnerFactionName
                + "\n下次升级:\t" + upText
                + "\n税收:\t" + taxText
                + "\n原派系:\t" + tw.FactionName;
            yield return new UiMapMarker(new Vector2(tw.X, tw.Z), MapGroupOf(tw), colour, tw.Name, tip, 0, 1f);
        }
    }

    // 右键菜单：只给「城镇居民」派系角色加一个「对话」项
    //（交谈走自定义对话事件，不走事件 1，所以引擎不再把这群人标成可对话/黄色高亮）
    public IEnumerable<UiMenuVerb> MenuVerbs(UiMenuTargetContext c)
    {
        if (c.Target.Kind == UiMenuTargetKind.Building)
        {
            string? bid = c.Target.Id;
            int payCost;
            if (bid != null && _paySites.TryGetValue(bid, out payCost))
            {
                yield return new UiMenuVerb("花钱直接建（c." + payCost.ToString() + "）", () =>
                    c.Enqueue(new HousePayBuildCommand(bid) { Tick = c.Tick }));
            }
            yield break;
        }
        if (c.Target.Kind != UiMenuTargetKind.Character)
        {
            yield break;
        }
        CharacterSnapshot? target = c.Target.Character;
        int folk = _townsfolkFaction;
        if (target == null || folk < 0 || target.Faction != folk || target.IsPlayer || target.Animal || target.Down)
        {
            yield break;
        }
        if (c.Selected.Count == 0)
        {
            yield break;
        }
        CharacterId talker = c.Selected[0];
        if (talker.IsNone || talker == target.Id)
        {
            yield break;
        }
        yield return new UiMenuVerb("对话", () =>
            c.Enqueue(new HouseTalkCommand(talker.Slot, talker.Generation, target.Id.Slot, target.Id.Generation) { Tick = c.Tick }));
    }

    public void SetOpen(bool open)
    {
        _open = open;
    }

    public void SelectTab(int tab)
    {
        _tab = Math.Clamp(tab, 0, Tabs.Length - 1);
    }

    public string Describe()
    {
        string state = _open ? "open" : "closed";
        return "房屋窗口: " + state + " | 标签: " + Tabs[Math.Clamp(_tab, 0, Tabs.Length - 1)];
    }

    public Vector2? MeasureWindow(MeitouHudContext ctx)
    {
        return _open ? new Vector2(WindowWidth, WindowHeight) : null;
    }

    // Esc：窗口打开时先关窗口，而不是让游戏打开设置面板。
    // 有其他界面（背包/概览/暂停等）开着时不抢，先让游戏按原规则关它们。
    public bool KeyInput(UiKeyInput input)
    {
        if (!_open || !input.Cancel || input.Ctrl || input.Shift || input.Alt)
        {
            return false;
        }
        if (input.OpenScreens.Count > 0)
        {
            return false;
        }
        _open = false;
        return true;
    }

    // ---------------------------------------------------------------- 右上角按钮

    public void DrawButton(MeitouHudContext ctx, IMeitouCanvas canvas, UiRect rect)
    {
        float s = canvas.Scale;
        UiTokens t = canvas.Tokens;
        HousePanelState? panel = FindPanel(ctx);
        if (panel != null)
        {
            _townsfolkFaction = panel.TownsfolkFaction;
        }
        RefreshMapCache(ctx.Snapshot.Extras);

        // 与 HUD 建造按钮同样的结构：Plate 底板 + 内缩 3 的图标
        canvas.Plate(rect, t.RadiusButton);
        UiRect inner = new UiRect(rect.X + 3f * s, rect.Y + 3f * s, rect.Width - 6f * s, rect.Height - 6f * s);

        if (_open)
        {
            // 窗口打开时给图标描一圈铜色边（与 Meitou 焦点环同色系）
            Vector4 rim = t.BrassLight;
            canvas.Fill(inner, new Vector4(rim.X, rim.Y, rim.Z, 0f), t.RadiusButton, new Vector4(rim.X, rim.Y, rim.Z, 0.55f), 1.5f);
        }

        if (canvas.ImageButton("house-button", inner, IconFile, disabled: false, tint: null, tooltip: Tooltip) == MeitouClick.Left)
        {
            _open = !_open;
        }
    }

    // ---------------------------------------------------------------- 窗口

    public void DrawWindow(MeitouHudContext ctx, IMeitouCanvas canvas, UiRect rect)
    {
        if (!_open)
        {
            return;
        }
        float s = canvas.Scale;
        UiTokens t = canvas.Tokens;
        int tab = Math.Clamp(_tab, 0, Tabs.Length - 1);
        string title = Tabs[tab];

        // 标题条：与概览窗口一致，内嵌 PaperCard（左右 10、顶部 8、高 38）
        UiRect head = new UiRect(rect.X + 10f * s, rect.Y + 8f * s, rect.Width - 20f * s, 38f * s);
        canvas.PaperCard(head, 4f);

        // 关闭按钮（右上角小 forged 按钮）
        float xSize = 24f * s;
        UiRect closeR = new UiRect(head.X + head.Width - xSize - 7f * s, head.Y + (head.Height - xSize) * 0.5f, xSize, xSize);
        if (canvas.Button("close", closeR, "x"))
        {
            _open = false;
        }

        // 标题文字：当前标签名（与概览窗口一样用 Secondary 墨色大写字母）
        float titleSize = 16.5f;
        float titleMaxW = MathF.Max(0f, closeR.X - head.X - 14f * s - 10f * s);
        string fitted = canvas.FitText(title, titleMaxW, titleSize, uppercase: true);
        float titleY = head.Y + (head.Height - titleSize * s * 1.3f) * 0.5f;
        canvas.Text(fitted, head.X + 14f * s, titleY, titleSize, t.Secondary, uppercase: true);

        // 顶部标签栏：管理 / 军队 / 规则（选中=PaperCard，未选中=ForgedButton，同概览窗口）
        UiRect bar = new UiRect(rect.X + 12f * s, rect.Y + 46f * s + 6f * s, rect.Width - 24f * s, 30f * s);
        float gap = 5f * s;
        float tabW = (bar.Width - gap * (Tabs.Length - 1)) / Tabs.Length;
        for (int i = 0; i < Tabs.Length; i++)
        {
            UiRect r = new UiRect(bar.X + i * (tabW + gap), bar.Y, tabW, bar.Height);
            if (i == tab)
            {
                canvas.PaperButton("tab-" + i, r, Tabs[i]);
            }
            else if (canvas.Button("tab-" + i, r, Tabs[i]))
            {
                _tab = i;
            }
        }

        // 分隔线（与概览窗口同位置）
        float ruleY = bar.Y + bar.Height + 6f * s;
        canvas.Rule(rect.X + 12f * s, ruleY, rect.Width - 24f * s);

        // 内容区
        UiRect contentR = new UiRect(rect.X + 12f * s, ruleY + 8f * s, rect.Width - 24f * s, MathF.Max(0f, rect.Y + rect.Height - 10f * s - (ruleY + 8f * s)));
        if (tab == 0)
        {
            DrawManage(ctx, canvas, contentR, s);
        }
    }
}

internal sealed partial class HouseUiExtension(HouseUi ui) : IUiExtension
{
    public string Id => HouseMod.ModId;

    public void Register(UiRegistration registration)
    {
        registration.AddKeyInput(ui.KeyInput);
        registration.AddMenuVerbs(ui.MenuVerbs);
        registration.AddMapMarkerFilter(ui.MapMarkerFilter);
        registration.AddMapMarkers(ui.MapMarkers);
    }
}
