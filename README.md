# Kenshi Meitou 修改器与代码 Mod 合集

一组面向 **Meitou Launcher** 的 Kenshi 修改器与游戏内代码 Mod，包含一个带控制面板的修改器（KenshiTrainer）和两个玩法扩展 Mod（KenshiExecute、KenshiHouse）。

> **重要：本仓库所有内容均基于 Meitou Launcher 开发**
>
> 需要 **Meitou Launcher**（Meitou 运行时 0.49.1，code-mod API 11，对应 Meitou 启动的 Kenshi 1.0.68 "Newland"）。
> 通过 Meitou Launcher 启动游戏。
> **原版 Steam Kenshi（kenshi_x64.exe）无法加载代码 Mod，也不能使用其中任何功能。**
>
> **已验证可用的版本：Meitou Launcher 1.31.0 + Meitou 运行时 0.49.1 + Kenshi 1.0.68 (Newland)。**

## 内容一览

| 名称 | 类型 | 说明 |
|---|---|---|
| [KenshiTrainer](#kenshitrainer修改器) | 修改器（控制面板 exe + 游戏内 Mod） | 无敌、负重无上限、物品叠 99、训练倍率、立即完工/研究、加钱等 |
| [KenshiExecute](#kenshiexecute处决开关) | 游戏内 Mod | 在小队 AI 面板加「处决」开关：小队成员处决倒地未死的敌人 |
| [KenshiHouse](#kenshihouse占领城镇与城镇管理) | 游戏内 Mod | 占领 NPC 城镇、城镇管理界面、税收、城镇升级成长、花钱直接建等 |

适用说明：均为**单人游戏**用，多人/服务器未测试。修改通过游戏自身的模拟 API 完成（不是内存修改），效果随存档正常保存。

## 安装

所有 Mod 都安装在 `<Kenshi 目录>\mods\<Name>\`，并在 `<Kenshi 目录>\data\mods.cfg` 里启用。

### KenshiTrainer（修改器）

1. 运行 `trainer\KenshiTrainer.exe`。
2. 首次运行会自动查找 Kenshi 目录（读取 `%LOCALAPPDATA%\Meitou\launcher.json` 的 `KenshiPath`，也可点「选择游戏目录…」手动选择），然后自动：
   - 把内置的 Mod 文件写入 `<Kenshi>\mods\KenshiTrainer\`；
   - 在 `<Kenshi>\data\mods.cfg` 末尾追加 `KenshiTrainer.mod`（首次修改前备份为 `mods.cfg.bak_kenshitrainer`）。
3. 通过 Meitou Launcher 启动游戏并进入存档；面板状态区显示「● 已连接游戏」后即可使用。

详细功能和使用方法见 [`trainer/使用说明.txt`](trainer/使用说明.txt)。

### KenshiExecute / KenshiHouse（手动安装）

1. 把 `mods\<Name>\` 整个文件夹拷到 `<Kenshi 目录>\mods\<Name>\`（文件夹名必须与 `.mod` 文件名一致）。
2. 在 `<Kenshi 目录>\data\mods.cfg` 末尾追加一行 `<Name>.mod`（建议先备份该文件）。
3. 在 `<Kenshi 目录>\data\__mods.list` 末尾追加一行 `<Name>`（CRLF 换行）。
4. 重启游戏（经 Meitou Launcher 启动）即可生效；之后也可在 Meitou Launcher 的 Mod 列表里管理勾选。

### 卸载

在 `<Kenshi>\data\mods.cfg` 删除对应的 `<Name>.mod` 行（或在 Meitou Launcher 的 Mod 列表里取消勾选），再删除 `<Kenshi>\mods\<Name>\` 文件夹即可。

## KenshiTrainer（修改器）

由两部分组成：`KenshiTrainer.exe`（WinForms 控制面板，.NET Framework 4.x，Windows 自带运行库）+ 游戏内代码 Mod（`mods\KenshiTrainer\`）。两者通过本机命名管道 `MeitouKenshiTrainer_v1` 通信。

**开关（持续生效）：**

- **无敌模式（全队）**：玩家小队所有成员受到的伤害归零（近战、弩箭、酸雨、火、毒都包括），保留正常受伤动画和战斗，不掉血不流血。
- **取消重量限制（全队）**：小队成员负重上限 ×1001，负重惩罚（跑速、战斗、训练）消失。
- **物品叠到 99（当前角色）**：当前角色物品栏里数量 ≥ 2 的物品堆叠数变为 99 并持续生效（用掉后自动补回）。
- **训练 10 倍 / 100 倍（当前选中角色）**：当前选中角色获得的所有技能经验放大 10/100 倍（两者互斥，切换选中角色自动生效）。

**按钮（点一下执行一次）：**

- **立即完成建筑**：立即建完所有己方未完工工地（自动补满材料，不消耗材料）。
- **立即研究**：立即完成当前正在研究的课题。
- **加钱 +10000**：玩家金钱 +10000，可重复点击。
- **修复溢出血量**：把身体部位超过上限的血量夹回正常上限（清理旧修改器遗留的溢出值）。
- **填满饱食度**：一键把小队所有角色饱食度拉满。

状态区显示：连接状态、玩家金钱、当前角色、正在研究的课题、最近一条操作结果。

## KenshiExecute（处决开关）

在游戏的「小队 AI」面板新增一个「**处决**」开关：

- 打开后，不在交战中的玩家小队成员会走到附近（约 50 米）**倒地但未死**的敌对目标旁边，播放 "chop down static" 处决动作并用游戏的 `CombatSystem.Execute` 把目标杀掉。
- 开关状态随存档保存；也可用控制台命令 `kenshi-execute [on|off]` 切换。
- 行为通过游戏自身的 AI 目标（mod goal / duty）驱动，不是脚本强改任务。
- 注：处决使用攻击者当前武器（空手则用拳头），低武术角色用拳头处决较慢（约 30~40 秒），这是原版囚犯处决同款数值。

## KenshiHouse（占领城镇与城镇管理）

一个城镇占领 + 城镇经营玩法的 Mod。安装后游戏右上角 Feedback 按钮下方出现一个房子图标按钮（「管理」），点击打开与「小队」概览窗同样式的管理窗口，顶部标签：**管理 / 军队 / 规则**（军队、规则为预留页）。

**占领 NPC 城镇：**

- **战斗占领**：杀光或关押（不论被谁）镇内该镇派系的武装人员（执法/军事职业的卫兵驻军）→ 自动占领；离开城镇后城镇归属切换到玩家派系（地图变玩家色），可在镇内像自己前哨一样建造。
- **废墟占领**：走进被摧毁的城镇/村子废墟（不含实验室/军械库等纯遗迹）弹出「占领」对话框，可免费占领；镇内破损建筑可在管理界面花钱修复（c.200/栋）。
- **城镇居民**：城镇归玩家后，原派系的平民、酒保、守军被清掉，由 Mod 重新刷出 **「城镇居民」派系**（与玩家结盟、对玩家非敌意）的守卫/商人/居民，带改名（城镇守卫/城镇商人/城镇居民）和专属对话。
- 兜底处理：已占领城镇的城门保持未锁常开、商店门常开，清理 Reactive World 等带来的占屋者家具。

**管理窗口（「管理」标签页）：**

- 顶部汇总条（已占领数量、钱税/天、货物税/天、待配送货物数）、等级筛选栏、树形城镇列表（等级徽章 + 名字 + 原派系 + 税收摘要，低等级据点可挂在更高等级城镇下，自动/手动挂靠）。
- 右侧详情：基本信息、税收设置、挂靠关系、人口与升级、建筑修复等。

**税收：**

- **钱税**：每 24 游戏小时按城镇等级直接加猫咪（200 / 400 / 700 / 1200 / 1800 / 3000 每天）。
- **货物税**：按该镇生产建筑的产物累计（每种货物每天 10 × 生产建筑数量），生成「待配送货物」。
- **收税箱**：研究「物品贮藏技术」后可建的新建筑（改名的金属箱模型，建造菜单「储具」里独立分组「收税箱」）。
- **收税商队**：有货物待配送时，在城外刷出「城镇居民」派系商队走到你在镇内建的收税箱卸货。

**占领城镇成长体系：**

- 每镇有类型（村/镇、军事据点/要塞）与等级（1-3 级，共 6 档）。
- 人口随时间增长（每天 +2 ~ +10，上限 = 镇内床位数），升级需要人口达标 + 建筑要求达标（房屋/炮塔/城门/研究），并消耗猫咪（500 ~ 12000）。
- 等级越高：税越高、人口增长越快、重刷的守卫/居民越多；地图上有 Mod 自绘的玩家派系色城镇图标（村/镇/军事据点/要塞）和详细 tooltip。

**花钱直接建：**

- 右键**已占领城镇内**自己未完工的工地 → 菜单多出「花钱直接建（c.N）」。
- 价格 = 未交材料的市场基价总和（向上取整），点选后扣猫咪、补满材料并立即完工（与正常完工走同一条游戏路径）；钱不够会提示猫咪不足。

## 从源码编译

源码在 `src\`，对应关系：

| 源码 | 产物 |
|---|---|
| `src\mod\TrainerMod.cs` | `mods\KenshiTrainer\KenshiTrainer.dll` |
| `src\mod\KenshiExecute\ExecuteMod.cs` | `mods\KenshiExecute\KenshiExecute.dll` |
| `src\mod\KenshiHouse\*.cs` | `mods\KenshiHouse\KenshiHouse.dll` |
| `src\exe\TrainerUi.cs` | `trainer\KenshiTrainer.exe` |

### 游戏内 Mod（.NET 11，用 Roslyn csc + Meitou 运行时程序集）

```bash
RUNTIME="<Kenshi目录>/VERSION1/versions/0.49.1"
OUT="mods/<Name>/<Name>.dll"
dotnet "C:/Program Files/dotnet/sdk/10.0.404/Roslyn/bincore/csc.dll" \
  -nologo -nostdlib+ -target:library -langversion:latest -nullable:enable -optimize+ -debug- \
  -out:"$OUT" \
  -r:"$RUNTIME/MeitouClient.dll" -r:"$RUNTIME/Meitou.Simulation.dll" \
  -r:"$RUNTIME/Meitou.Data.dll" -r:"$RUNTIME/Meitou.Core.dll" \
  -r:"$RUNTIME/System.Private.CoreLib.dll" -r:"$RUNTIME/System.Runtime.dll" \
  -r:"$RUNTIME/System.Collections.dll" -r:"$RUNTIME/System.Linq.dll" \
  -r:"$RUNTIME/System.Memory.dll" -r:"$RUNTIME/System.Numerics.Vectors.dll" \
  -r:"$RUNTIME/System.Threading.dll" \
  "src/mod/<源码文件>.cs"
```

- `KenshiTrainer.dll`：`src/mod/TrainerMod.cs`
- `KenshiExecute.dll`：`src/mod/KenshiExecute/ExecuteMod.cs`
- `KenshiHouse.dll`：`src/mod/KenshiHouse/*.cs`（6 个文件一起编译）

要点：所有引用都用游戏运行时目录（`VERSION1\versions\0.49.1`）里的 DLL，不要混用系统 SDK 的 10.x 程序集。

### 控制面板 exe（.NET Framework 4.x，用系统自带 csc）

```bat
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ ^
  /out:trainer\KenshiTrainer.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /resource:mods\KenshiTrainer\KenshiTrainer.dll,KenshiTrainer.dll ^
  /resource:mods\KenshiTrainer\meitou.json,meitou.json ^
  /resource:mods\KenshiTrainer\KenshiTrainer.mod,KenshiTrainer.mod ^
  src\exe\TrainerUi.cs
```

exe 通过内嵌资源携带 Mod 文件（资源名分别为 `KenshiTrainer.dll`、`meitou.json`、`KenshiTrainer.mod`），编译时需先编好 `mods\KenshiTrainer\` 下的三个文件。

## 仓库结构

```
.
├── README.md
├── trainer/
│   ├── KenshiTrainer.exe        控制面板（单文件，内置 Mod）
│   └── 使用说明.txt
├── mods/
│   ├── KenshiTrainer/           KenshiTrainer 修改器的游戏内 Mod（meitou.json + dll + .mod）
│   ├── KenshiExecute/           KenshiExecute Mod 成品
│   └── KenshiHouse/             KenshiHouse Mod 成品（含 house.png 按钮图标）
└── src/
    ├── exe/TrainerUi.cs         控制面板源码
    └── mod/
        ├── TrainerMod.cs
        ├── KenshiExecute/ExecuteMod.cs
        └── KenshiHouse/*.cs
```

每个 Mod 文件夹里的 `meitou.json` 是 Meitou 的代码 Mod 清单（id、apiVersion、程序集、入口类），`<Name>.mod` 是空的 FCS 清单文件（mods.cfg 按它启用）。

## 说明与限制

- 已在 **Meitou Launcher 1.31.0 + Meitou 运行时 0.49.1（code-mod API 11）+ Kenshi 1.0.68 (Newland)** 上测试通过，使用该版本组合即可。更高版本的 Meitou/游戏未测试（代码 Mod API 可能变化）；原版 Steam Kenshi 无法使用。
- 修改是通过游戏自身模拟 API 在游戏内生效的（不是内存修改器），所以改动能正常随存档保存；但存档写入后通常不能降级回未修改状态，建议先备份存档。
- 仅面向单人游戏；多人/服务器未测试。
- 各 Mod 之间的互操作性：三个组件互相独立，可同时启用；与其它 Mod（如 Reactive World）共用的改动点（如城镇归属）KenshiHouse 已做兜底，但仍建议先备份存档。
