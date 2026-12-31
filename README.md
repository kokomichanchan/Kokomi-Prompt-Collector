<div align="center">

# 扣扣米提示词收集器 · Kokomi Prompt Collector

**自动收集 QQ 群友分享的 AI 绘画提示词的本地工具**

无注入读取 QQNT 聊天窗口 · 离线规则 + 可选多模型 AI 复核与故障补位 · 顺藤摸瓜配原图 · 本地网页管理与免费规格预览生图

[![Release](https://img.shields.io/github/v/release/kokomichanchan/Kokomi-Prompt-Collector?style=flat-square&color=f0d080&label=最新版本)](https://github.com/kokomichanchan/Kokomi-Prompt-Collector/releases/latest)
[![License](https://img.shields.io/badge/License-GPL--3.0-blue?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square)](#快速开始)
[![Runtime](https://img.shields.io/badge/开箱即用-独立%20exe%20免装%20Python-22c55e?style=flat-square)](#快速开始)
[![Privacy](https://img.shields.io/badge/数据存储-纯本机%20data%2F-4caf50?style=flat-square)](#隐私与安全)

<p>
<a href="https://github.com/kokomichanchan/Kokomi-Prompt-Collector/releases/latest"><b>⬇️ 下载最新版（GitHub）</b></a>
&nbsp;·&nbsp;
<a href="https://gitee.com/kokomichan/Kokomi-Prompt-Collector/releases"><b>🇨🇳 国内镜像（Gitee）</b></a>
&nbsp;·&nbsp;
<a href="docs/使用说明.md"><b>📖 完整使用说明</b></a>
&nbsp;·&nbsp;
<a href="https://github.com/kokomichanchan/Kokomi-AI-Image-Finder"><b>🖼️ 配套：扣扣米原图检索器</b></a>
</p>

<img src="docs/preview_overview.jpg" alt="扣扣米提示词收集器全景预览" width="960">

</div>

---

## 为什么做这个工具？

QQ 绘画交流群刷屏极快：群友刚发完一张好看的图和一长串提示词，过半小时就被聊天记录冲没了；手动复制又容易漏掉配图、忘了作者、复制进一堆杂乱参数。

**扣扣米提示词收集器**就在你后台默默守着打开的 QQ 群窗口——**不改 QQ、不注入插件、不截图、不 OCR**，自动把群里闪过的好词、原图、生图元数据和发送者整理进你的本地词库，随时一秒搜出来、一键复制、一键套画风角色预览生图。

---

## 三步上手 · 全流程一览

<div align="center">
<img src="docs/preview_workflow.jpg" alt="三步工作流与列表详情视图" width="960">
</div>

1. **QQ 群窗口正常开着就行**：支持「挡住也刷新」模式、一键把群窗口藏到屏幕外、聊天窗口假死自动下拉复活、息屏守护。
2. **自动收词 + 顺藤摸瓜配原图**：离线规则毫秒级初筛；遇到群友回 `kkt` / `kko` / `kk` / `@某人` 追问提示词时，自动顺着引用链找到前面发的群友原图并读取元数据。
3. **本地网页秒搜 · 复制 · 预览 · 迁移**：权重高亮上色、正负拆分一键复制、免费规格预览生图、一键去参数分享、支持导出 TXT / 带图 Excel / `.kokomi.zip` 整库迁移。

---

## 核心亮点

### 1. 顺藤摸瓜配原图 · 元数据识别与小番茄还原

<table>
<tr>
<td width="46%" align="center">
<img src="docs/preview_flow.jpg" alt="顺着引用与 kkt 追问自动关联群友原图" width="380">
</td>
<td width="54%" valign="top">

- **多路径自动配图**：顺着回复引用、`kkt` / `kko` / `kk` 追问与 `@目标` 精准匹配群友发的图，多人同时问词也不串图。
- **全格式元数据读取**：识别 **NovelAI**（含 V3～V5 隐写元数据）、**ComfyUI**（可一键下载工作流）、**SD WebUI / Forge / SwarmUI / Fooocus** 等常见生成参数。
- **小番茄混淆自动还原**：群里发出的打乱混淆图自动本地还原并读取原图元数据，还原图与原图可自由切换。
- **拖图看参数 & 一键去参数复制**：把任意图片拖进网页即可查看完整参数（不写入词库）；复制分享前点「去参数复制」可彻底洗掉 PNG 文本块与隐写元数据。

</td>
</tr>
</table>

### 2. 离线开箱可用 · 多模型 AI 复核与故障自动补位

| 能力 | 说明 |
| --- | --- |
| **纯离线默认可用** | 内置针对 **NovelAI V3～V5、SD、ComfyUI、Midjourney** 调优的词表与语法打分器，**默认不联网**即可准确收词 |
| **多后端自由接入** | 可按需接入 **Claude Code**、**Codex**、**Antigravity**、**dsh（DeepSeek）**、**Google AI Studio**、**Ollama / LM Studio** 或任意 OpenAI 兼容接口，自动生成中文标题、画面概括与关键词 |
| **主 AI → 补位 1 → 补位 2** | 主 AI 遇到**额度用完（冷 30 分钟）**、**网络超时（冷 5 分钟）**或**登录过期**自动无缝切补位，到期自动试切回主 AI；单条内容安全拒答可单独交补位补救而不冷却主 AI |
| **额度与安全保护** | 支持批量攒条发送、每日总调用上限（超限自动退回离线规则）、按需查余额与 30 分钟本地缓存 |

### 3. 可选免费规格预览生图（NovelAI / Takoma）

- **严守免费档位不扣 Anlas**：默认锁定 ≤ 1024×1024、≤ 28 步，自动模式遇到可能扣费的情况立即拦截暂停。
- **本地角色与画风替换**：支持只换角色、只加画风、或同时替换；自动保留画师串与互动标签；卡片详情提供**单次「原词生图」**快捷按钮，无需改全局设置。
- **防刷屏与多档节流**：支持手动排队 / 自动生图、生图间隔、每小时 / 每日上限，以及**同用户短时间防刷屏**（默认 2 分钟内最多自动生 3 张，超出仍收录提示词）。
- **整洁目录与倒序命名**：自动生成图与手动生成图分目录存放，文件名带倒序序号与日期标题，Windows 按名称或按时间排序最新图都在最前。

### 4. 高效浏览 · 导出迁移 · 自动静默更新

- **高级检索**：支持逗号多词 AND、空格=下划线、`-排除词`、`"完整标签"` 精确匹配，以及按群、时间、配图/生图状态、QQ 号和备注筛选。
- **流畅大页浏览**：默认 **卡片 + 瀑布流**（可随时切对齐 / 列表模式），大图滚轮缩放吸附（适应窗口 / 1:1），鼠标侧键后退/前进，一键老板键隐私模糊（长按可调模糊度），新消息进来绝不跳页。
- **三种导出 & 跨版本迁移**：
  - **纯文本 `.txt`**：每行一段提示词，适合脚本与批量导入；
  - **带图 `.xlsx`**：每行含提示词 + 生成图缩略图 + 群友图缩略图，兼容各版本 Excel / WPS / LibreOffice；
  - **卡片迁移包 `.kokomi.zip`**：打包提示词、收藏、备注、群友图与生成图，直接拖进网页即可选择**增量合并**或**全量覆盖**。
- **应用内自动静默更新 & 数据维护**：
  - GitHub 优先、国内不通或慢速自动切 Gitee 镜像，下载强制校验 **SHA-256**，等 AI 与生图全空闲后后台无窗静默更新并重启，20 秒探活失败自动回滚，**绝不触碰 `data/`**。
  - 内置定期自动清理旧普通闲聊（默认 30 天，只删闲聊绝不删提示词、收藏和手动标记），保持数据库长期轻快。

---

## 快速开始（免装 Python，解压即用）

- **系统要求**：Windows 10 / 11 + 新版 QQ（QQNT 9.9 及以上）
- **无需安装 Python、无需配置环境**

1. 前往 **[GitHub Releases](https://github.com/kokomichanchan/Kokomi-Prompt-Collector/releases/latest)**（或国内镜像 **[Gitee 发行版](https://gitee.com/kokomichan/Kokomi-Prompt-Collector/releases)**）下载 `Kokomi-Prompt-Collector-v版本号.zip`。
2. **解压**到任意常用文件夹（请勿直接在压缩软件临时窗口里双击运行）。
3. 双击 **`扣扣米提示词收集器.exe`**：程序在右下角托盘静默运行，自动打开本地网页（默认 `http://127.0.0.1:8765/`）。
4. 保持需要收集的 QQ 群聊窗口打开即可自动开始收集。

> **停止程序**：右键任务栏右下角心海托盘图标 →「退出 → 确认退出」，或在网页「设置 → 数据」里点「退出」。

<details>
<summary>开发者：从源码运行 / 自行打包（需要 Python 3.10+）</summary>

```powershell
git clone https://github.com/kokomichanchan/Kokomi-Prompt-Collector.git
cd Kokomi-Prompt-Collector
# 方式一：双击 启动.bat（自动安装依赖并启动）
# 方式二：手动运行单元测试
python -m unittest discover -s app/tests -v
```

</details>

更多进阶配置（挡住也刷新、AI 接入与补位、生图换角色、常见问题排查）请阅读 **[完整使用说明](docs/使用说明.md)**。

---

## 隐私与安全

- **纯本机存储**：全部聊天记录、提示词数据库、群友图、生成图、运行日志和设置均保存在程序目录的 `data/` 文件夹内。
- **默认离线零上传**：AI 判断与预览生图默认关闭；仅在你主动配置并开启后，才向你指定的模型/生图服务发请求。检查更新仅向 GitHub / Gitee 发公开 GET 请求，不携带任何用户信息，也可在设置里关闭。
- **密钥不外泄**：API Key / NovelAI Token / Takoma 登录码仅存在本机 `data/设置.json`，绝不回传到前端页面。
- **转发提醒**：分享给朋友时请只转发官方发布包，**切勿打包你自己的 `data/` 目录**。

---

## 目录结构（发行包）

```text
扣扣米提示词收集器-v1.00/
├─ 扣扣米提示词收集器.exe   双击直接运行（无黑框、自动托盘常驻并打开网页）
├─ _internal/              内置运行环境与依赖库（请勿删除）
├─ version.txt             当前版本号（供自动更新比对）
├─ 使用说明.md              完整使用说明
├─ LICENSE                 GPL-3.0 开源协议
└─ data/                   （首次运行自动生成）你的本地词库、图片、日志与设置
```

---

## 开源协议与致谢

- 本项目源码以 **[GNU GPL-3.0](LICENSE)** 协议开源。
- 托盘与网页图标（`app/icon.ico`、`app/web/icon.png`）及宣传图中的角色形象版权归原作者所有，不在 GPL-3.0 授权范围内；如需替换为自定义图标，可运行 `python app\make_icon.py "你的图片路径"`。
- 配套推荐：**[扣扣米原图检索器](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder)** —— 同一套界面风格与 QQ 缓存图片 MD5 规则，搭配使用体验最佳。
