# Trados Studio 2024 MCP Server 使用说明

## 1. 安装位置

```
D:\Soft\AI\trados-mcp\
├── server\
│   └── trados_mcp_server.py        # Python FastMCP Server（前端）
└── TradosWorker\
    ├── Program.cs                   # C# Worker 入口
    ├── Commands.cs                  # C# 命令实现
    ├── TradosWorker.csproj          # 项目文件（.NET Framework 4.8）
    └── bin\
        └── TradosWorker.exe         # 编译产物（运行时自动调用）
```

## 2. 架构说明

采用 **Python FastMCP + C# Worker 双进程架构**：

- **Python 层** (`trados_mcp_server.py`)：使用 FastMCP 框架，通过 stdio 与 Claude Code 通信，提供标准 MCP 工具接口。
- **C# Worker 层** (`TradosWorker.exe`)：.NET Framework 4.8 进程，直接调用 Trados Studio 2024 SDK（`Sdl.ProjectAutomation`），通过 stdin/stdout NDJSON 协议与 Python 层通信。

```
Claude Code ←→ [stdio] ←→ Python FastMCP ←→ [stdin/stdout NDJSON] ←→ C# TradosWorker ←→ Trados SDK
```

## 3. 前置要求

- **Trados Studio 2024**（Studio 18）已安装：`C:\Program Files (x86)\Trados\Trados Studio\Studio18\`
- **Python 3.12+**：`C:\Python314\python.exe`
- **FastMCP**：`pip install mcp`
- **.NET Framework 4.8**（Windows 自带）

## 4. MCP 注册配置

已通过 Claude Code CLI 注册（user scope，所有项目可用）：

```bash
claude mcp add trados -s user -- C:\Python314\python.exe D:\Soft\AI\trados-mcp\server\trados_mcp_server.py
```

验证连接状态：

```bash
claude mcp list
# 预期输出：
# trados: C:\Python314\python.exe D:\Soft\AI\trados-mcp\server\trados_mcp_server.py - ✓ Connected
```

> 注意：修改 MCP 配置后需重启 Claude Code 会话才能生效。

## 5. 可用工具一览（43 个）

> 在 Claude Code 中用自然语言描述需求即可，工具名仅供参考。

### 5.1 连接测试

| 工具 | 说明 |
|------|------|
| `ping` | 测试 Trados Worker 是否正常运行 |

### 5.2 项目管理

| 工具 | 说明 |
|------|------|
| `create_project` | 创建新翻译项目（指定源语言、目标语言、源文件、可选模板） |
| `open_project` | 打开已有 .sdlproj 项目 |
| `add_files` | 向项目添加源文件 |
| `remove_file` | 从项目移除源文件（按 ID 或文件名） |
| `list_project_files` | 列出项目中的源文件和目标文件 |
| `get_project_stats` | 获取项目分析统计（匹配率、字数） |

### 5.3 翻译流程

| 工具 | 说明 |
|------|------|
| `analyze_files` | 执行 Scan → Convert → Copy → Analyze 全流程 |
| `pre_translate` | 使用 TM/Provider cascade 自动预翻译，可控匹配阈值 |
| `pre_translate_with_perfectmatch` | 挂载参考双语 SDLXLIFF 后做 PerfectMatch 预翻译 |
| `apply_perfectmatch` | 仅运行 PerfectMatch 任务（须先挂载参考文件） |
| `generate_target` | 生成最终目标语言文件 |
| `update_tm` | 将项目翻译回写到主 TM（可附加自定义字段标签） |
| `run_task` | 运行指定自动任务（13 种任务 ID，见 §6.5） |
| `run_qa_check` | 运行 QA 验证器（标签/数字/术语一致性），返回结构化消息 |

### 5.4 TM 管理

| 工具 | 说明 |
|------|------|
| `create_tm` | 创建新的 .sdltm 翻译记忆库 |
| `add_tm` | 向项目挂载 TM（可配置 update/concordance/penalty） |
| `remove_tm` | 从项目卸载指定 TM |
| `import_tmx` | 将 TMX 文件导入到 .sdltm |
| `export_tmx` | 从 .sdltm 导出 TMX 文件（全量） |
| `export_tmx_with_filter` | 带过滤条件导出 TMX（仅导出匹配 TU） |
| `search_tm` | 搜索 TM（常规/Concordance 模式 + 最低匹配分） |
| `tm_filter_search` | 按多维过滤条件搜索 TU（contains/regex/日期/字段） |
| `delete_tm_entries` | 按过滤条件批量删除 TU（默认 dry-run） |
| `merge_tms` | 合并多个同语言对 .sdltm 到目标 TM |
| `add_tm_field` | 向 TM 添加自定义字段（Text/List/Integer/DateTime 等） |
| `add_tu` | 向 TM 添加单条 TU（纯文本） |
| `update_tu` | 按 ResourceId 更新单条 TU 的源/译文 |
| `delete_tu` | 按 ResourceId 删除单条 TU |
| `alignment` | 原文+译文对齐对批量写入 TM（Origin=Alignment） |

### 5.5 术语库管理

| 工具 | 说明 |
|------|------|
| `create_termbase` | 创建新的 .sdltb 术语库（可选 XDT 模板） |
| `add_termbase` | 向项目挂载术语库 |
| `search_termbase` | 查询术语库（源→目标语对） |
| `import_terms_from_excel` | 从 Excel 批量导入术语到 .sdltb |
| `export_termbase_to_excel` | 整个 .sdltb 导出为 xlsx（每语言一列） |

### 5.6 双语审校

| 工具 | 说明 |
|------|------|
| `bilingual_export` | 导出双语审校 .docx |
| `bilingual_import` | 把审校后的 .docx 回灌到 SDLXLIFF（支持自动扫描/显式映射） |

### 5.7 报告与分析

| 工具 | 说明 |
|------|------|
| `export_analysis_report` | 导出完整分析报告 JSON（10 类匹配 + 跨文件统计） |
| `export_report` | 导出指定任务报告到文件（Xml/Html/Excel） |

### 5.8 OpenAI Provider（AI 翻译）

| 工具 | 说明 |
|------|------|
| `add_openai_provider` | 注册 OpenAI Provider for Trados Studio 到项目 cascade |
| `list_translation_providers` | 列出项目所有翻译提供者（TM/PM/AI） |
| `remove_translation_provider` | 按 URI 或 scheme 移除提供者 |
| `translate_sdlxliff_with_openai` | 单文件模式：直接用 OpenAI Provider 翻译 .sdlxliff |

## 6. 使用示例

在 Claude Code 中用自然语言即可，以下为常见场景。

### 6.1 测试连接

```
ping Trados Worker
```

### 6.2 创建项目并翻译

```
创建英译俄项目 Manual_Translation 到 D:\Projects\Manual，源文件 D:\docs\manual.docx，TM 用 D:\TM\en-ru.sdltm
```

### 6.3 完整翻译流程

```
对项目 D:\Projects\Manual：
1. 分析文件
2. 预翻译（min_score=75）
3. 跑 QA 验证
4. 生成目标文件
5. 翻译回写到主 TM
```

### 6.4 TM 操作

```
# 过滤搜索
在 D:\TM\en-ru.sdltm 中搜索源含 "valve" 且 2025 年后修改的 TU

# 过滤删除（先 dry-run）
删除 D:\TM\en-ru.sdltm 中 changed_by="old_user" 的 TU（先 dry_run）

# 合并 TM
合并 D:\TM\a.sdltm 和 D:\TM\b.sdltm 到 D:\TM\merged.sdltm

# 过滤导出 TMX
把 D:\TM\en-ru.sdltm 中 2026 年新增的 TU 导出到 D:\export.tmx

# 单条 CRUD
向 D:\TM\en-ru.sdltm 加一条 TU: "control valve" → "регулирующий клапан"
更新 ResourceId=123 的译文为 "..."
删除 ResourceId=456

# 对齐
把 D:\old_src.txt 和 D:\old_tgt.txt 按行对齐后写入 D:\TM\en-ru.sdltm
```

### 6.5 术语库操作

```
创建中英俄三语术语库 D:\Term\proj.sdltb
从 D:\terms.xlsx 导入术语（A 列中文，B 列英文）
把 D:\Term\proj.sdltb 整库导出为 xlsx 给客户审阅
```

### 6.6 双语审校工作流

```
为项目 D:\Projects\Manual 导出双语 Word 给审校员
审校员改完后回灌：bilingual_import 自动扫描 BilingualReview 目录
```

### 6.7 OpenAI AI 翻译

```
单文件 AI 翻译：D:\file.sdlxliff 中译俄，用 Studio 中已配置的 connection "gpt-5.4"
项目级：把 OpenAI Provider 加到项目 cascade 末尾，再 pre_translate
```

### 6.8 运行特定任务

`run_task` 支持以下任务 ID：

| task_id | 说明 |
|---------|------|
| `Scan` | 扫描文件 |
| `ConvertToTranslatableFormat` | 转换为可翻译格式 |
| `CopyToTargetLanguages` | 复制到目标语言 |
| `PerfectMatch` | Perfect Match |
| `AnalyzeFiles` | 分析/字数统计 |
| `PreTranslateFiles` | 预翻译 |
| `GenerateTargetTranslations` | 生成目标文件 |
| `UpdateMainTranslationMemories` | 更新主 TM |
| `PopulateProjectTranslationMemories` | 填充项目 TM |
| `ExportFiles` | 导出文件 |
| `VerifyFiles` | QA 验证 |
| `WordCount` | 字数统计 |
| `PseudoTranslateFiles` | 伪翻译 |

## 7. 语言代码参考

常用语言代码（Trados 格式）：

| 语言 | 代码 |
|------|------|
| 英语（美国） | `en-US` |
| 中文（简体） | `zh-CN` |
| 俄语 | `ru-RU` |
| 德语 | `de-DE` |
| 法语（法国） | `fr-FR` |
| 日语 | `ja-JP` |
| 韩语 | `ko-KR` |
| 西班牙语（墨西哥） | `es-MX` |
| 葡萄牙语（巴西） | `pt-BR` |
| 意大利语 | `it-IT` |

## 8. 故障排查

### Worker 无法启动

1. 确认 Trados Studio 2024 已安装
2. 确认 `TradosWorker.exe` 存在于 `trados-mcp\TradosWorker\bin\`
3. 如需重新编译，使用 Visual Studio 或 MSBuild 编译 `TradosWorker.csproj`

### MCP 连接失败

1. 运行 `claude mcp list` 检查状态
2. 如显示断开，重启 Claude Code 会话
3. 确认 Python 和 FastMCP (`mcp` 包) 已安装

### 项目操作报错

- 路径使用反斜杠 `\` 或正斜杠 `/` 均可
- .sdlproj 路径可以直接指向文件，也可以指向包含 .sdlproj 的目录
- TM 文件必须是 .sdltm 格式
