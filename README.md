# DivaScanner — Project DIVA Mod 冲突扫描器

![License](https://img.shields.io/badge/license-MIT-blue)
![Version](https://img.shields.io/badge/version-0.1.0--beta-orange)

DivaScanner 是专为 **Project DIVA** 制作的 Mod 冲突扫描工具，能够快速扫描 Mod 目录，检测不同 Mod 之间的 ID 冲突（ObjectSet / Object / Texture / Sprite），并提供一键修复功能。

---

## 功能特性

- **快速扫描** — 流式解析 `_db.bin` 文件，识别 4 种 ID 类型的冲突
- **智能修复** — 自动分配空闲 ID 并替换，支持单个修复或批量修复
- **多语言界面** — 支持中文（简/繁）、英文、日文、韩文、法文、西班牙文、意大利文
- **多选操作** — TreeView 复选框支持批量勾选，相同 ID 自动级联选中
- **忽略管理** — 可忽略特定 Mod 或单个冲突，配置持久化保存
- **config.toml 识别** — 自动读取 Mod 目录下的 `config.toml` 以识别禁用状态

---

## 下载与安装

1. 前往 [Releases](https://github.com/yydfh33/DivaScanner/releases) 页面
2. 下载最新版 `DivaScanner-vX.X.X-beta.zip`
3. 解压到任意目录，运行 `DivaScanner.WinForms.exe` 即可，**无需安装**

> ⚠️ **依赖**：需要安装 [.NET 8.0 Runtime (Windows)](https://dotnet.microsoft.com/download/dotnet/8.0)  
> 如已安装可跳过，`DivaScanner` 启动时会自动检测。

---

## 使用说明

1. 点击 **浏览...** 选择你的 Project DIVA `Mods` 目录（如 `SONG\Mods`）
2. 点击 **开始扫描**，等待扫描完成
3. 左侧树状列表将显示所有存在冲突的 Mod：
   - 展开 Mod 节点可查看具体冲突的 ID 和对手 Mod
   - 勾选复选框可选中多个冲突进行批量操作
   - 相同 `(Type, ID)` 的冲突会自动级联选中
4. 右键点击冲突节点可：
   - **修复自身** — 修改当前 Mod 的 ID，保留对手不变
   - **修复对手** — 修改对手 Mod 的 ID
   - **忽略此冲突** — 暂时跳过该冲突
5. 工具栏提供 **批量修复** / **批量忽略** 按钮，支持多选操作
6. 点击 **生成报告** 可导出 `mod_id_report.txt` 到 Mods 目录

---

## 选项说明

| 选项 | 说明 |
|------|------|
| ☑ 含禁用Mod | 勾选后扫描包含 `config.toml` 中 `enabled = false` 的 Mod |
| ☑ 显示忽略项 | 勾选后显示已忽略的 Mod / 冲突（灰色显示） |
| 🌐 全部展开 / 全部折叠 | 快速展开或折叠所有 Mod 节点 |

---

## 支持的语言

| 语言 | 代码 | 切换方式 |
|------|------|----------|
| 简体中文 | ZhCn | 默认 |
| 繁体中文 | ZhTw | 语言下拉菜单 |
| English | EnUs | 语言下拉菜单 |
| 日本語 | JaJp | 语言下拉菜单 |
| 한국어 | KoKr | 语言下拉菜单 |
| Français | FrFr | 语言下拉菜单 |
| Español | EsEs | 语言下拉菜单 |
| Italiano | ItIt | 语言下拉菜单 |

---

## 技术栈

- **.NET 8.0** / **C# 12**
- **Windows Forms** (WinForms)
- **MikuMikuLibrary** — 用于解析 Project DIVA 的 `_db.bin` 文件格式

---

## 编译（开发者）

```bash
git clone https://github.com/yydfh33/DivaScanner.git
cd DivaScanner
dotnet build -c Release
```

输出位于 `bin/Release/net8.0-windows/`。

---

## 许可证

MIT License — 详见 [LICENSE](LICENSE)（如有）。

---

## 问题反馈

如有 Bug 或功能建议，欢迎前往 [Issues](https://github.com/yydfh33/DivaScanner/issues) 提交。
