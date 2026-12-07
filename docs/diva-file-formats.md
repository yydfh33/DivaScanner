# Mega Mix+ 的文件是怎么串起来的

这份文档记的是 DivaScanner 所有判断规则背后的事实依据：一个模块从编号走到画面上要经过哪些文件、谁引用谁、以及**什么样的冲突才真的有后果**。

写它的直接原因是：判断一个 mod 有没有问题时，只看文件大小和名字会得出错误结论。本文档里每一条都有实测数字和复查方法，踩过的坑也一并记下。

基于 Steam 版 Hatsune Miku Project DIVA Mega Mix+ 实际 mod 样本整理。

---

## 1. 加载机制

### 加载顺序

游戏根目录的 `config.toml` 里有一个 `priority = [...]` 数组，**它就是加载顺序，排在前面的赢**。DivaModManager 里上下拖动 mod 改的就是这个数组。

每个 mod 自己的 `config.toml`：

```toml
enabled = true
name = "OPD Play Gen"          # 可选，作者给的名字
version = "1.0"
author = "ModAuthor"
dll = ["OPDPlayGen.dll"]       # 这个 mod 带的插件
include = ["."]
use_cache = true               # 插件自己的键
```

### 一个文件要满足哪三条才会被加载

**出处**：DivaModLoader 的源码 `Source/DivaModLoader/ModLoader.cpp` 和 `Config.cpp`
（github.com/blueskythlikesclouds/DivaModLoader）。装出来是游戏根目录的 `dinput8.dll`、
`config.toml`、`mods` 文件夹三样，实测版本为 `version = "0.0.10"`。
**这一层是 DivaModLoader 的事，不是 ReDIVA 的** —— ReDIVA 是引擎重实现，它不知道 `mods` 文件夹存在。

三条缺一不可：

1. **mod 文件夹名列在根 `config.toml` 的 `priority` 里。**
   `Config::init` 把 `priority` 读进一个数组；`ModLoader::init` 只在这个数组**非空**时按它逐项挂载，
   **没列出的文件夹一个都不碰**。数组为空时才改为按文件夹名排序挂载全部。
   `priority` 非空时，未列出的文件夹不会被挂载；同一个文件夹名也可能在 `priority` 中被重复列出。

2. **该 mod 自己的 `config.toml` 没写 `enabled = false`。**
   `initMod` 读的是 `config["enabled"].value_or(true)` —— 没有这个键按**启用**算。

3. **文件落在 `<mod 文件夹>/<include 里的某一项>/<游戏的 rom 目录名>/…` 上。**
   `initMod` 把 `include` 数组的每一项拼成一个挂载根；
   `InitRomDirectoryPaths` 再拿游戏自己的 rom 目录名逐个接到每个挂载根后面，
   不存在的剔掉，剩下的**插到游戏 rom 目录列表的最前面**（所以 mod 赢过本体）。

   **`include` 是个真键，不是摆设。** 多数 mod 写 `include = ["."]`，即挂载根就是 mod 文件夹本身；mod 也可以在 `include` 中填写单个或多个子目录，且支持多层相对路径（例如 `["dlc/use_song_name"]`）。
   例如某歌词 mod 使用 `["dlc/use_song_name"]`，挂载清单中会出现 `mods/<mod>/dlc/use_song_name`；
   某歌曲包的 `config.toml` 里注释掉的几行同样写明 `include = [".", "Archive"]`，
   改成那样之后 `<某歌曲包>/Archive/rom/2d/mod_spr_db.bin` 就会被加载。
   **所以「这个文件会不会被加载」必须读 `include`，不能把挂载根写死成 mod 文件夹。**

   游戏的 rom 目录名是多段的：`rom`、`rom_steam/rom`、`rom_steam_cn/rom`、
   `rom_steam_tw/rom`、`rom_steam_en/rom`、`rom_steam_fr/rom`、`rom_steam_ge/rom`、
   `rom_steam_it/rom`、`rom_steam_kr/rom`、`rom_steam_sp/rom`、`rom_ps4/rom`。
   实测库里的形状确实是 `<某多语言饰品 mod>/rom_steam_cn/rom/…`，不是 `…/rom_steam_cn/…`。
   **这 11 个目录名不是同时都在游戏的列表里。** 按语言分的那 8 个
   （`rom_steam_cn/rom`、`rom_steam_tw/rom`、`rom_steam_en/rom`、`rom_steam_fr/rom`、
   `rom_steam_ge/rom`、`rom_steam_it/rom`、`rom_steam_kr/rom`、`rom_steam_sp/rom`）
   只有和 Steam 语言设置对上的那一个在列表里，其余 7 个不在，那 7 个目录下的 mod 文件
   一份都不读。详见下面「一个 mod 的同一类文件放了好几份时，读哪一份、写哪几份」。
   第一层叫 `base`、`dlc`、`font`、`logs`、`roms`、`Archive`、`MissingF2ndItems` 的，
   只有被 `include` 点名时才挂 —— 上述歌词 mod 的 `dlc/use_song_name` 就挂上了。

**另外**：`priority` 由 toml++ 按 TOML 数组解析，所以它**可以跨行写、可以带注释**。
任何「按行取引号里的字符串」或「按 `]` 紧跟行尾定界」的读法在跨行写法下都会漏。

### 合并还是覆盖，取决于文件名有没有 `mod_` 前缀

| | 规则 | 例子 |
|---|---|---|
| **`mod_` 开头的数据库** | **合并**进游戏本体的同名数据库，按编号对齐 | `mod_obj_db.bin`、`mod_tex_db.bin`、`mod_spr_db.bin`、`mod_gm_module_tbl.farc`、`mod_gm_customize_item_tbl.farc`、`mod_chritm_prop.farc`、`mod_str_array.toml` |
| **不带 `mod_` 的普通文件** | **按路径整份覆盖**：`priority` 里第一个带这个路径的 mod 赢，其余 mod 的那份**以及游戏本体的那份，都不会被读** | `rom/bone_data.bin`、`rom/objset/*.farc`、`rom/osage_play_data/*.farc`、`rom/skin_param/*.txt`、`rom/2d/spr_*.farc` |

整份覆盖这一点很重要：**不存在「mod 里没写的部分回退到原版」这回事**。赢家那个文件里没有的东西就是没有了。

### 一个 mod 的同一类文件放了好几份时，读哪一份、写哪几份

mod 作者常把同一个文件往好几个语言目录里各放一份。实测某多语言饰品 mod 把
`mod_spr_db.bin` 放了 9 份：`rom/2d/` 一份（不分语言），加上
`rom_steam_cn/rom/2d/`、`rom_steam_en/rom/2d/`、`rom_steam_fr/rom/2d/`、
`rom_steam_ge/rom/2d/`、`rom_steam_it/rom/2d/`、`rom_steam_kr/rom/2d/`、
`rom_steam_sp/rom/2d/`、`rom_steam_tw/rom/2d/` 各一份。这 9 份内容相同
（md5 都是 `52e7e730d428628567a34d583e2e70c7`），每份里只有一条
`ID 49281 / SPR_CMNITM_THMB471 / spr_cmnitm_thmb471.bin`。

**别的 mod 的几份内容不一定相同**：部分多语言补丁 mod 的 9 份 `spr_db.bin` 两两不同，
某歌曲包的 `rom/2d/mod_spr_db.bin`（25 条 sprite set）和
`Archive/rom/2d/mod_spr_db.bin`（3 条）装的是不同的歌。
所以不能把「好几份」当成「同一份的副本」。

**工具的三条决定：**

1. **读编号、在界面上显示路径：只认游戏真正读的那一份**，由 `LoadedPaths` 回答，
   不要在当地自己判断。游戏语言取自 Steam（`steam_appid.txt` 是 1761390，
   读取 `appmanifest_1761390.acf` 中的 `"language"` 字段；例如 `"tchinese"` 对应后缀 `tw`），
   因此游戏只读 `rom/` 和当前语言对应的 `rom_steam_<语言>/rom/` 下面的文件，
   其余 7 个语言目录下的一份都不读。
   **前提未验**：「游戏的 rom 目录列表只含当前语言那一个」这条是从目录命名和实测推的，
   没去 DivaModLoader 或 ReDIVA 的源码里核过。若它不成立，那 7 份也会被读，
   第 1 条就要改成「每一份都算」，第 2、3 条不变。

2. **改写已有的名字或编号：每一份都改，一份不漏。**
   包括游戏现在不读的那 7 个语言目录下的那几份，也包括 `include` 没点名、
   当前挂不上的那几份（`<某歌曲包>/Archive/`）。理由：用户在 Steam 里换游戏语言、
   或按作者注释把 `include` 改成 `[".", "Archive"]` 之后，没改到的那份会把旧编号带回来。
   代价是每一份各留一个 `.bak`，还原窗口的列表相应变长。

3. **新增条目：只能写进带 `mod_` 前缀的那种文件。**
   不带前缀的 `spr_db.bin` 是按路径整份覆盖游戏本体的同名文件（见上一节），
   往里加条目等于连带决定它覆盖掉的本体全部内容。一份带前缀的都没有时，
   新建 `<挂载根>/rom/2d/mod_spr_db.bin`，不要新建不带 `mod_` 前缀的。

**这三条只能有一个地方实现**，由各扫描和修复入口统一调用。

### 缩略图要两步：先按 ID 找到 sprite set，再按路径加载它指的 farc

一个配件或模块的缩略图是这么找到的：

1. 配件编号 N → **游戏本体 `spr_db.bin` 里 N 那条 sprite set 的 ID**。
   例：本体 `SPR_CMNITM_THMB685` 的 ID 是 3641，`SPR_CMNITM_THMB829` 的是 3765。
2. 合并后这个 ID 上生效的那一条 → 它的**文件名**字段。
3. 按**路径**加载 `rom/2d/<文件名去掉扩展名>.farc`：`priority` 靠前的 mod 赢，
   都没有就用游戏本体 .cpk 里那份。这一步和别的普通文件一条规则。
4. 在那个 farc 里按**图的名字**取图。

**`mod_spr_db.bin` 按 ID 合并，不按名字。** ID 撞上本体某条就整条替换掉它，
名字和文件名随之改成 mod 写的。名字本身不参与加载。

**实测**：某 Module 合集 mod 的配件是 685/686/687，它的三条 sprite set
用的 ID 是 3641/3642/3643——正是本体 685/686/687 那三条——而名字写成
`SPR_CMNITM_THMB829/830/831`、文件名写成 `spr_cmnitm_thmb829.bin` 等。
于是配件 685 查 ID 3641，拿到文件名 829，加载 `spr_cmnitm_thmb829.farc`，
显示的是它自己的图，**名字叫 829 不影响**。代价是本体 `SPR_CMNITM_THMB829`
（ID 3765）指向的也是这个文件名，于是本体配件 829（LUKA CA 巡音ルカヘア）
的缩略图也变成了它的图。

**怎么复查**：按 16 字节一条读 `spr_db.bin` 的 sprite set 表（ID、名字偏移、
文件名偏移、序号），别拿正则在字节里搜，按正则搜原始字节容易漏条目。
`ClassicSpriteDatabase.TryReadSets` 就是按这个结构读的。

**编号超出本体范围时另有一条路，未验证。** 某扩展范围的 mod 的配件在 7500 起、
它那 67 条 sprite set 的 ID 全是本体没有的大数（本体 ID 只到 4582），显示正常。
超范围时最可能是按名字 `SPR_CMNITM_THMB7500` 找，但没验过。
验法：把它某一条的 ID 改成另一个全库没人用的值，进游戏看那件配件的缩略图还在不在——
还在就是按名字，没了就是另有机制。

**一个编号没有对应的 farc，就没有缩略图。** 改编号时如果没有一条指向新编号那个 farc
的 sprite set，缩略图就消失；`ModuleRenumber.EnsureSpriteSet` 为此会补一条，
ID 从全库和本体都没用过的值里取（见 `FreeSpriteIds`）。

### Future Tone Customization 要 `_FT` 那张图

`Future Tone Customization` 为它改过样子的
sprite set 声明名字以 `_FT` 结尾的图：`ITM_IMG_FT`、`MD_IMG_FT`。它的 ID 全是本体没有的
大数，所以它**不替换**本体那些条目，而是新增；但它要的那张 `_FT` 图是在**赢下那条路径的
farc** 里找的。赢家是别的 mod、而那个 farc 里只有 `ITM_IMG` 没有 `ITM_IMG_FT` 时，
什么都画不出来。

如果 `Future Tone Customization` 在游戏根目录 `config.toml` 的 `priority` 里排在其他同名路径 mod 之后，列在它前面的 mod 就会赢下共用的 `rom/2d/spr_*.farc` 路径；当赢家 farc 里只有旧样式图而没有 `_FT` 图时，对应的缩略图就会显示为空白。

解析 `priority` 时需要注意：`priority` 可以跨行写，且 mod 文件夹名本身也可能带有 `]`（例如 `[Tag] Sample Mod`）。如果直接用 `\[(.*?)\]` 去截那一行，数组会在内嵌的 `]` 处提前截断；单行写法需要锚定行尾的 `]`（`^\s*priority\s*=\s*\[(.*)\]\s*$`），更稳妥的做法是按完整 TOML 数组解析（`LoaderConfig.ReadPriority` 与 `ScanEngine.LoadOrder` 均已考虑该情况）。

修法是往赢下路径的那个 farc 里补一张照抄原图的 `_FT`，见
`SpriteSetContents.AddPictures`；这类 mod 的编号就是它要替换的那个，不能改。

**本体的几个数字**（复查用）：sprite set 3926 条、ID 范围 0–4582；
配件表 588 条、编号散落在 0–1200；`spr_db.bin` 在 .cpk 里有 15 份，实测内容一致。

### 一张图集里可以有不止一张图

`Future Tone Customization` 的 dll 里写着 `SPR_SEL_MD%03dCMN_MD_IMG_FT` 和 `SPR_CMNITM_THMB%03d_ITM_IMG_FT`，它的画面**按图的名字**取 `_FT` 那一张。游戏本体的 `spr_db.bin` 里 `_MD_IMG_FT`、`_ITM_IMG_FT` 各 0 次——这套图是它带进来的，它自带 403 个两张图的 farc（`MD_IMG` + `MD_IMG_FT`）去顶替本体那批一张图的。

所以同一个路径上，别的 mod 带的旧样式 farc（只有一张）赢了之后，本体的画面照常显示，`Future Tone Customization` 的画面空白。

图集里图的名字，数据库和 farc 两边写法不一样，而且不止一种：

| 数据库里 | farc 里 |
|---|---|
| `SPR_SEL_MD217CMN_MD_IMG_FT` | `MD_IMG_FT` |
| `SPR_SEL_PVTMB_6300`（集合名是 `SPR_SEL_PVTMB_<包名>`） | `6300` |

第二种是 ThumbnailSplitter 改过集合名、图名没跟着改。两种的共同点是**farc 里的名字是数据库里那个名字的尾段，按下划线切**。

### ThumbnailSplitter 只拆歌曲包新加的歌，游戏本体那 258 张仍按路径争

读 `!  ThumbnailSplitter\farc_splitter_report.txt` 和两份 `spr_sel_pvtmb.farc` 可见：

- 它为每个歌曲包写一份 `spr_sel_pvtmb_<mod 文件夹名的 MD5>.farc`，登记在它自己的 `rom\2d\mod_spr_db.bin` 里。
  报告原文 `Original thumbnails have been filtered out, not included in mod files`：
  拆出来的文件里**只有这个包自己新加的歌**，游戏本体的 258 首（报告开头 `Original thumbnail count: 258`）不在里面。
- 所以游戏本体那 258 首歌的图**仍从 `rom\2d\spr_sel_pvtmb.farc` 这个路径读**，`priority` 排最前的那一份赢。
  被拆开的包自带的那 258 张，和没被拆开的 mod 一样在争这个路径。
- 某曲绘替换 mod（`mod.json`：`Reverts illustrations to the ones seen in AFT/FT.`，没有 `mod_spr_db.bin`）的 farc 里正好是这 258 张，
  报告写 `No mod-specific thumbnails found`。它排在某大型歌曲包后面，它的画不显示；
  258 张图名在某大型歌曲包那份里都有，压缩数据全部不同（没解码比像素，解码要的 `MikuMikuLibrary.Native.X64.dll` 未随工具附带）。
- 把它排到最前也不行：别的 mod 也改了这 258 张里的某几张，会被它覆盖。这是**按图**冲突，只能把各家的图合进一份。
  DivaScanner 的文件页现在只能按 mod 报「这一份没进游戏」，说不出是哪几张图；按图比对记在待办。

### 游戏本体的内容分装在 22 个平台前缀下

`rom/`、`rom_ps4/rom/`、`rom_switch/rom/`、`rom_steam/rom/`、`rom_steam_dlc/rom/`、`rom_ps4_patch/rom/` ……**PC 版全部都加载**。

**别和上面那条搞混**：这 22 个前缀是**游戏本体 .cpk 里面**的目录，用来判断「游戏本体有没有这个文件」；
上面「一个文件要满足哪三条才会被加载」里那 11 个是 DivaModLoader 挂在**每个 mod 文件夹下面**的目录名。
两张名单不一样（本体有 `rom_switch/rom/`、`rom_steam_dlc/rom/`，mod 那边实测没有），用途也不一样。

所以判断「这个文件游戏本体有没有」时，必须把所有前缀归到同一个 `rom/` 相对路径下再比。早期只认裸 `rom/` 会漏掉大部分本体文件。

---

## 2. 一个模块从编号走到画面

```
module.N.id                          mod_gm_module_tbl.farc → gm_module_id.bin
  ├─ 名字   module.N                rom/lang2/mod_str_array.toml（可带 2 字母语言前缀 en. cn. ja. …）
  ├─ 缩略图                         rom/2d/spr_sel_md<N>cmn.farc    ← 先按 ID 查 spr_db，再按路径加载
  │                                 rom/2d/spr_cmnitm_thmb<N>.farc
  │                                 见上面「缩略图要两步：先按 ID 找到 sprite set，再按路径加载它指的 farc」
  ├─ 拍照贴纸                        rom/photo_print/stamp/module/stamp_md_sub_<N>_00.tga
  └─ cos.M.id                       mod_chritm_prop.farc → <chara>itm_tbl.txt（文本）
  │    module.N.cos 写成 COS_<Costume ID + 1>：游戏读出 COS_ 后的数再减 1（ReDIVA src/CRE/module_table.cpp
  │    第 291–292 行，sscanf "COS_%03d" 后 cos--，提交 207c2704）。例：某 Module mod 的 Module 62021
  │    写 cos=COS_62022，穿的是 cos.M.id=62021。itm_tbl 的 cos.M.id 读进来不加不减。
       └─ cos.M.item.K = item.N.no
            ├─ item.N.objset.0 = MIKITM4003            ← 按【对象集名】引用，不是按编号
            │    └─ mod_obj_db.bin: MIKITM4003 → rom/objset/mikitm4003.farc，另带一个对象集编号（例 49230）
            │         ├─ mikitm4003_obj.bin   网格 + 材质，材质里写着【贴图编号】
            │         └─ mikitm4003_tex.bin   TXP 容器，贴图本体就在这里
            ├─ item.N.data.obj.0.uid = MIKITM4003_JOHA_OUTER_03__DIVSKN   ← 【对象名】，不是对象集名
            │    ├─ 物理   rom/osage_play_data/<对象名小写>.farc
            │    └─ 皮肤   rom/skin_param/ext_skp_<对象名小写>.txt
            └─ item.N.data.tex.K.org/chg = 贴图【名字】→ 在 mod_tex_db.bin 里查编号

配件  cstm_item.N.id（配件编号）      mod_gm_customize_item_tbl.farc → gm_customize_item_id.bin
      cstm_item.N.bind_module = module.N.id
      cstm_item.N.obj_id      = item.N.no        ← 是【道具编号】，不是对象集编号
      cstm_item.N.parts       = KAMI / …
      名字 customize.N                           rom/lang2/mod_str_array.toml

骨架  rom/bone_data.bin   普通文件，整份覆盖
```

### 三条容易搞反的引用关系

**(a) `cstm_item.N.obj_id` 是道具编号，不是对象集编号。**

绝大部分 `cstm_item.*.obj_id` 对应同一个 mod 的 `item.N.no`，未在本 mod 道具表中找到的条目通常指向游戏本体的道具。

推论：**改道具编号时必须同步改 `cstm_item.N.obj_id`**，否则配件指空。

**(b) 对象集名（objset）和对象名（uid）是两回事，osage / skin_param 跟着对象名走。**

`item.N.objset.0 = MIKITM4003` 是对象集；`item.N.data.obj.0.uid = MIKITM4003_JOHA_OUTER_03__DIVSKN` 是这个集里的一个对象。物理和皮肤参数文件按**对象名**命名：

```
rom/osage_play_data/mikitm4003_joha_outer_03__divskn.farc
rom/skin_param/ext_skp_mikitm4003_joha_outer_03__divskn.txt
```

所以**只改对象集名不影响这两类文件**。实测：`Mod A` 的对象集被改成 `MIKITM4804` 之后，对象名仍是 `MIKITM4003_JOHA_OUTER_03__DIVSKN`，那两个文件照样对得上。

**(c) 贴图跟着对象集压缩包走，`mod_tex_db.bin` 只做编号↔名字。**

`Mod A` 与 `Mod A (Variant)` 的 `rom/objset/mod_tex_db.bin` 逐字节相同（17 条记录），但各自身体的贴图是独立的 TXP：

```
Mod A             mikitm4804_tex.bin   37 张   17 892 188 字节
Mod A (Variant)   mikitm4003_tex.bin   33 张   16 148 472 字节
```

每个对象集加载自己压缩包里的贴图，**两个 mod 共用同一份贴图数据库不会让它们互相贴错皮**。

---

## 3. 容器格式

### FArc / FArC（.farc 压缩包）

```
魔数 4 字节："FArc"（不压缩）或 "FArC"（每条目 gzip）
头部长度 4 字节，大端
对齐    4 字节，大端
条目：
   FArc:  名字\0 + 偏移(4,大端) + 大小(4)                =  8 字节
   FArC:  名字\0 + 偏移(4)      + 压缩后大小(4) + 原大小(4) = 12 字节
```

> **坑**：按 8 字节读 FArC，条目名会解析成 `['', 'm4804_tex.bin', 'mikitm4804_obj.bin']` 这种错位结果。写临时探针时务必按魔数区分步长。

也有加密的 `FARC` 变体，读不了。游戏把对象集放在 `rom/objset` 下，这个变体在常见 mod 里只用于物理数据和精灵图，那两类不含贴图编号。

### TXP（`*_tex.bin`，贴图容器）

```
魔数 4 字节："TXP\x03"
偏移 4  : 张数
偏移 12 起：各张的偏移数组
```

### bone_data.bin（骨架数据库）

```
魔数 4 字节：20 27 10 09
偏移 4  : 骨架数量
偏移 8  : 骨架偏移数组的位置
偏移 12 : 骨架名偏移数组的位置
```

原版 11 套骨架：`CMN MIK RIN LEN LUK MEI KAI HAK NER SAK TET`，每套 185 根骨头。

代码里用 `FileDifference.Between`（`DiffKind.Skeleton`，走 MikuMikuLibrary 的 `BoneDatabase`）比较，不要靠文件大小判断。

---

## 4. 什么冲突才真的有后果

| 冲突 | 后果 | 依据 |
|---|---|---|
| 同一路径两份普通文件、内容不同 | 输的那份**完全不进游戏** | 整份覆盖 |
| 同一路径两份内容逐字节相同 | 无 | 覆盖谁都一样 |
| 输的那份与游戏本体相同 | 无 | 本来就是原版 |
| `rom/osage_play_data/*.farc` 路径冲突 | **无**，前提见 §4.1 | OPDPlayGen |
| 两个 mod 同一个 module / cos / item / cstm_item 编号 | 只出一个 | 数据库按编号合并 |
| 两个 mod 同一个对象集编号、记录逐字节相同且指向同一份文件 | 无 | 本来就是同一个东西 |
| 两个 mod 同一个对象集编号、名字或文件不同 | **待实测**，配件按编号引用，至少对配件有害 | — |

### 4.1 OPD（osage_play_data）为什么不要紧

`mods/OPDPlayGen/OPDPlayGen.dll` 和 `mods/OPDPlus/OPDPlus.dll`（`use_cache = true`，都启用）。README 原话：

> "Generates OPD files on demand if not present. Also allows files to be cached. It only generates cache for missing motions or modules. If FARC with OPD is present, and OPD file inside that FARC is present too, it won't do anything and will load existing data."

所以：路径上有谁的 OPD 就用谁的，一个都没有就现场生成并缓存。OPD 的路径冲突不会让任何 mod 不工作。

**这个结论的前提是 OPDPlayGen 装着并启用。** 前提不成立时结论也不成立——工具报这一类时要把前提一起写出来。

### 4.2 bone_data.bin 被换掉，不等于出问题

某身材修改 mod 自带的 `rom/bone_data.bin` 只有 76 112 字节，而游戏本体那份是 102 600 字节。

看起来像「小了 26 KB，少了东西，全库都在用这份残缺的」——**实测不是**：

```
                   骨架数   每套骨头数   骨头名
某身材修改 mod       11        185      与原版一致
原版                 11        185      —

FileDifference.Between: 增 0  删 0  改 1
   变的是: MEI (positions)
```

**11 套骨架一套不少，每套 185 根骨头一根不少，只有 `MEI` 这一套的骨头位置变了**——正是这个 mod 要做的事（修改角色身材对应的骨骼位置）。

小 26 KB 的原因是**名字表去重**：原版每套骨架各存一份骨头名（`n_hara_cp` 在文件里出现 11 次，字符串共 2296 个），这份共用一份名字表（出现 1 次，共 277 个）。骨架数据本身每套固定 6656 字节，11 × 6656 + 头 = 73 304，正好是文件头里记的 `0x11e58`。

**教训**：`bone_data.bin` 的大小差和字符串出现次数都不能用来判断内容缺失。必须用 `BoneDatabase` 正经解析。

---

## 5. 工具现在的判定，和已知盲点

### CollapseIdenticalCopies 的折叠规则

`ScanEngine.CollapseIdenticalCopies`（`ScanEngine.cs:1075`）：两个 mod 的数据库记录逐字节相同、且各自指向的文件也逐字节相同 → 折叠成一条，不报冲突。理由正当：那本来就是同一个东西。

**盲点：现在相同，不等于分家之后还相同。**

共存修复（`RepairEngine.MakeCoexist`）把一边的对象集改了名、改了文件名，这条折叠就失效了——可它已经让修复跳过了这个编号。实测后果：

```
Mod A             MIKITM4807 -> mikitm4807.farc   对象集编号 49232
Mod A (Variant)   MIKITM4803 -> mikitm4803.farc   对象集编号 49232
```

改名之前这两条记录完全一样，不构成冲突；改完才变成冲突。

**规则**：任何「让两个 mod 分家」的修复，都必须重新检查那些**因为相同而被折叠掉**的记录——分家动作本身会让它们不再相同。

### 判断一个 mod 「不好用」时该看什么

按后果从重到轻：

1. **它自己模块在用的模型文件被别的 mod 顶掉了**，且顶它的那份内容不同 → 那些模块会穿上别人的衣服
2. **道具改号后配件没跟上**（`cstm_item.N.obj_id` 指空）
3. **对象集编号和别的启用中 mod 撞了**
4. 数据库里有记录指向缺失文件，**且确实有道具引用那个对象集**

不要紧的（容易误判成问题的）：

- 缺的文件**没有任何道具引用**——数据库里的孤儿记录，打包时漏删。例：某 Module 合集 mod 的 `MIKITM6754 -> mikitm6754.farc`，它的道具表里没有任何 `item.N.objset.*` 指向 `MIKITM6754`
- 被顶掉的文件**与游戏本体逐字节相同**
- 被顶掉的是 `osage_play_data`（见 §4.1）
- `bone_data.bin` 被换掉（见 §4.2）

---

## 6. 复查方法

文档里的每个结论都可以用现成解析器复查。

- **解 .farc**：按魔数区分 8 / 12 字节步长，FArC 的条目内容是 gzip
- **读数据库编号**：`DbParser.Parse(path)` → `IdSets`
- **读对象集的贴图编号**：`ObjectSetEditor.Scan(modDir, unreadable, log)` → 每个 `ModObjectSet.TextureIds`
- **比两份文件差在哪**：`FileDifference.Between(a, b)`，认得 `.farc`、`bone_data.bin`、`.txt`/`.toml`
- **道具表**：`CostumeItemTable.Read(archive)`，`CostumeItemTable.ObjectSetsOf(item.Definition)`
- **加载顺序**：`LoaderConfig.ReadPriority(gameDir)`

用这些现成的解析器，不要在探针里手写格式——本文档记的坑基本都是手写解析踩出来的。
