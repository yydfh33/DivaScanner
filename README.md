# DivaScanner — Project DIVA Mega Mix+ Mod Conflict Scanner

![License](https://img.shields.io/badge/license-MIT-blue)
![Version](https://img.shields.io/badge/version-0.3.1-blue)

DivaScanner is a mod conflict scanner and repair tool built specifically for **Hatsune Miku: Project DIVA Mega Mix+** on PC (Steam, using DivaModLoader) — it does not target other titles in the Project DIVA series. It scans your `mods` folder, detects ID collisions and file overrides across mods, and resolves conflicts safely with backups and rollback.

---

## Features

- **Smart select** — One-click conflict picking for large mod libraries: for each clash, automatically picks the side to move (preferring the mod whose content is not shared by others, or the later release), while skipping inactive clashes, protected mods, base-game edits, and suspected duplicates awaiting review. Pair **Smart select** with **Batch repair** to resolve hundreds of clashes in one pass.
- **ID clashes (`ID 冲突`)** — Detects collisions across `ObjectSet`, `ObjectSetName`, `Texture`, `Sprite`, `SpriteImage`, `Module`, `Customize`, `Costume·<character>`, and `Item·<character>`. Ignores exact base-game copies, and supports `By mod` / `By ID` views, type filters, and search.
- **Files overridden or missing (`文件覆盖与缺失`)** — Lists shared file overrides by file or by mod (respecting DivaModLoader `priority`, `include`, and Steam language directories), base-game overrides, missing referenced files, broken module load chains, and missing `_FT` images for Future Tone Customization.
- **Safe repair & coexistence** — Supports single (`Repair this mod`, `Repair opponent`) and batch repair (`Batch repair`), mod protection (`Protect this mod (others move instead)`), linked `Module` / `Costume` / `Item` / `Customize` ID renumbering (updating `ITM_IMG`, `MD_IMG`, and `photo_print` stamps), `Texture` ID repair that rewrites object-set archive references, and duplicate-mod review with coexistence (`Make both work`).
- **Backups & restore (`Restore backups`)** — Creates `.bak` backups before the first modification, verifies every write with automatic rollback on failure, and provides an in-app **Restore backups** window supporting per-repair or per-file rollback.
- **Incremental rescans** — Unchanged files are reused from the cache, which is invalidated automatically whenever the parser changes.
- **Multi-language UI** — Chinese (Simplified/Traditional), English, Japanese, Korean, French, Spanish, Italian.
- **Ignore management & `config.toml` awareness** — Reads `config.toml` (`enabled`, `priority`, `include`) and lets you ignore a whole mod or a single conflict/file row.

---

## Download

1. Go to the [Releases](https://github.com/yydfh33/DivaScanner/releases) page
2. Download `DivaScanner-v0.3.1.zip`
3. Extract anywhere and run `DivaScanner.WinForms.exe` — **no installation required**

> **Requirement:** [.NET 8 Desktop Runtime (Windows)](https://dotnet.microsoft.com/download/dotnet/8.0)
> must be installed. Windows will tell you if it is missing when you start the program.

---

## Usage

1. Click **Select Mods Folder** and select your Project DIVA Mega Mix+ `mods` folder
2. Click **Start Scan** and wait for it to finish
3. Inspect the two tabs:
   - **ID clashes**: Switch between `By mod` and `By ID` views, filter by ID type or search, tick rows for batch actions, or right-click to **Repair this mod**, **Repair opponent**, **Protect this mod (others move instead)**, or **Ignore**
   - **Files overridden or missing**: Switch between `By file` and `By mod` views to inspect shared file overrides in DivaModLoader load order, base-game overrides, missing referenced files, broken module load chains, and `_FT` image fixes
4. Click **Smart select** to auto-tick one side per clash (or tick rows manually), then click **Batch repair** or **Batch Ignore** from the toolbar, or open **Restore backups** to roll back per repair or per file
5. Click **Export Report** to write `mod_id_report.txt` into the `mods` folder

Every repair backs each modified file up as `<name>.bak` before the first change, so the original file is always recoverable.

---

## Options

| Option | Meaning |
|---|---|
| ☑ Disabled(config.toml) | Also scan mods whose `config.toml` says `enabled = false` |
| ☑ Ignore rows identical to the game's own | Do not count entries copied unchanged from the base game |
| ☑ Show ignored | Show mods, conflicts, and file rows that have been ignored |
| 🌐 Expand All / Collapse All | Expand or collapse every tree node at once |

---

## Interface languages

| Language | Code | How to switch |
|---|---|---|
| English | EnUs | Default |
| 简体中文 | ZhCn | Language dropdown |
| 繁體中文 | ZhTw | Language dropdown |
| 日本語 | JaJp | Language dropdown |
| 한국어 | KoKr | Language dropdown |
| Français | FrFr | Language dropdown |
| Español | EsEs | Language dropdown |
| Italiano | ItIt | Language dropdown |

---

## Technical reference

See [docs/diva-file-formats.md](docs/diva-file-formats.md) for DivaModLoader path resolution, Project DIVA Mega Mix+ database and container formats, and conflict impact rules.

---

## Built with

- **.NET 8** / **C# 12**
- **Windows Forms**
- **[MikuMikuLibrary](https://github.com/blueskythlikesclouds/MikuMikuLibrary)** — reads and writes Project DIVA database and archive formats

---

## Building

```bash
git clone https://github.com/yydfh33/DivaScanner.git
cd DivaScanner
dotnet build -c Release
```

Output lands in `bin/Release/net8.0-windows/`.

---

## Contributors

- **yydfh33** — Creator & maintainer
- **Antigravity (Google DeepMind)** & **Claude** — AI development & review assistants

---

## License

MIT — see [LICENSE](LICENSE).

Third-party components and their licenses are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

---

## Feedback

Bugs and feature requests are welcome on the [Issues](https://github.com/yydfh33/DivaScanner/issues) page.

---
---

# 中文说明

DivaScanner 是专为 PC（Steam）版 **Hatsune Miku: Project DIVA Mega Mix+**（搭配 DivaModLoader）制作的 Mod 冲突扫描与修复工具，仅针对该作，不适用于 Project DIVA 系列其他作品。它能够扫描 Mods 目录，检测不同 Mod 之间的 ID 冲突以及文件覆盖与缺失情况，并在 `.bak` 备份与写入校验保护下完成更换 ID 或还原。

---

## 功能特性

- **智能全选（产品亮点）** — 面向大型 mod 库的一键自动勾选功能。面对每条冲突自动选出需要更换 ID 的一方（优先保留被其他 mod 共用的一方或较早发布的一方），同时自动跳过未启用冲突、受保护 mod、修改游戏本体条目的 mod 以及待核实的疑似重复 mod。点击 **智能全选** 后配合 **批量修复** 即可一次性安全处理大量冲突。
- **ID 冲突检测（ID 冲突）** — 支持检测 `ObjectSet`、`ObjectSetName`、`Texture`、`Sprite`、`SpriteImage`、`Module`、`Customize`、`Costume·<角色>`、`Item·<角色>` 的 ID 冲突；自动忽略与游戏本体完全相同的副本，支持 `按Mod` / `按ID` 视图、类型筛选与搜索。
- **文件覆盖与缺失检测（文件覆盖与缺失）** — 支持按文件或按 Mod 列出共用路径的文件覆盖情况（遵循 DivaModLoader 的 `priority`、`include` 与 Steam 语言目录规则）、与游戏本体同路径的文件、被引用但缺失的文件、加载链不完整的 `Module`，以及 `Future Tone Customization` 缺少 `_FT` 图的情况。
- **安全修复与共存** — 支持通过 **修复自身**、**修复对方** 与 **批量修复** 更换 ID，支持 **保护此 mod（冲突由对方修改）**；更换 `Module`、`Costume·<角色>`、`Item·<角色>`、`Customize` ID 时联动更新 `ITM_IMG`、`MD_IMG` 与 `photo_print` 贴纸；修复 `Texture` ID 时同步改写模型压缩包引用；支持在核实窗口中判定重复 Mod 共存（**更换一方的 ID，两个都保留**）。
- **备份与还原（还原备份）** — 首次修改前自动创建 `.bak` 备份，每次写入后重新读取校验，失败时自动回滚；内置 **还原备份** 窗口支持按一次修复或按单个文件还原。
- **增量重扫** — 未改动的文件复用缓存；解析器变更时缓存自动失效。
- **多语言界面** — 中文（简/繁）、英文、日文、韩文、法文、西班牙文、意大利文。
- **忽略管理与 `config.toml` 识别** — 自动读取 `config.toml`（`enabled`、`priority`、`include`），支持忽略整个 Mod、单条冲突或文件页条目，并支持随时取消忽略。

---

## 下载与安装

1. 前往 [Releases](https://github.com/yydfh33/DivaScanner/releases) 页面
2. 下载 `DivaScanner-v0.3.1.zip`
3. 解压到任意目录，运行 `DivaScanner.WinForms.exe` 即可，**无需安装**

> **依赖**：需要安装 [.NET 8 Desktop Runtime (Windows)](https://dotnet.microsoft.com/download/dotnet/8.0)。
> 若未安装，启动时 Windows 会给出提示。

---

## 使用说明

1. 点击 **选择 Mods 目录**，选中 Project DIVA Mega Mix+ 的 `mods` 文件夹
2. 点击 **开始扫描**，等待扫描完成
3. 在两个页面中查看扫描结果：
   - **ID 冲突**：切换 `按Mod` / `按ID` 视图，按类型筛选或搜索；勾选复选框执行批量操作，或右键菜单选择 **修复自身**、**修复对方**、**保护此 mod（冲突由对方修改）** 或 **忽略此冲突**
   - **文件覆盖与缺失**：切换 `按文件` / `按Mod` 视图，查看按 DivaModLoader 加载顺序排列的共用路径覆盖、与游戏本体同路径的文件、缺失文件、加载链不完整的 `Module` 以及 `_FT` 图补全项
4. 点击工具栏的 **智能全选**（或手动勾选冲突行），再点击 **批量修复** 或 **批量忽略**；也可通过 **还原备份** 按一次修复或按单个文件还原 `.bak` 备份
5. 点击 **生成汇总报告** 可将 `mod_id_report.txt` 写入 Mods 目录

每次修复前都会把被修改的文件备份为 `<名称>.bak`（仅在第一次修改前备份），原始文件始终可还原。

---

## 选项说明

| 选项 | 说明 |
|---|---|
| ☑ 含禁用Mod | 勾选后一并扫描 `config.toml` 中 `enabled = false` 的 Mod |
| ☑ 忽略与游戏本体相同的条目 | 勾选后不将与游戏本体完全相同的条目计入冲突 |
| ☑ 显示忽略项 | 勾选后显示已忽略的 Mod、冲突与文件页条目 |
| 🌐 全部展开 / 全部折叠 | 一键展开或折叠列表中的全部节点 |

---

## 技术参考

有关 DivaModLoader 路径解析、游戏数据库与容器格式以及冲突影响判定，请参阅 [docs/diva-file-formats.md](docs/diva-file-formats.md)。

---

## 技术栈

- **.NET 8** / **C# 12**
- **Windows Forms**
- **[MikuMikuLibrary](https://github.com/blueskythlikesclouds/MikuMikuLibrary)** — 用于读写 Project DIVA 的数据库与压缩包格式

---

## 编译（开发者）

```bash
git clone https://github.com/yydfh33/DivaScanner.git
cd DivaScanner
dotnet build -c Release
```

输出位于 `bin/Release/net8.0-windows/`。

---

## 贡献者

- **yydfh33** — 项目作者与维护者
- **Antigravity (Google DeepMind)** 与 **Claude** — AI 协助开发与审查

---

## 许可证

MIT — 详见 [LICENSE](LICENSE)。

第三方组件及其授权见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

---

## 反馈

如有 Bug 或功能建议，欢迎前往 [Issues](https://github.com/yydfh33/DivaScanner/issues) 提交。
