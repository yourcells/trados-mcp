"""
Trados Studio 2024 MCP Server
通过 FastMCP 暴露 Trados SDK 自动化功能，后端由 C# Worker 进程驱动。
"""
import json
import os
import subprocess
import sys
from pathlib import Path
from typing import Optional

from mcp.server.fastmcp import FastMCP

# ─── 配置 ────────────────────────────────────────────────────────

WORKER_EXE = os.environ.get(
    "TRADOS_WORKER_EXE",
    str(Path(__file__).parent.parent / "TradosWorker" / "bin" / "TradosWorker.exe"),
)

mcp = FastMCP(
    "trados",
    instructions=(
        "Trados Studio 2024 自动化 MCP Server。"
        "提供翻译项目管理、TM 管理、分析、预翻译、生成目标文件等功能。"
    ),
)


# ─── C# Worker 进程管理 ──────────────────────────────────────────

class WorkerProcess:
    """管理长驻 C# Worker 子进程的生命周期和 NDJSON 通信。"""

    def __init__(self, exe_path: str):
        self.exe_path = exe_path
        self.process: Optional[subprocess.Popen] = None

    def _ensure_running(self):
        if self.process is None or self.process.poll() is not None:
            if not os.path.isfile(self.exe_path):
                raise FileNotFoundError(f"TradosWorker.exe 不存在: {self.exe_path}")
            self.process = subprocess.Popen(
                [self.exe_path],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                bufsize=1,
            )

    def call(self, command: str, params: dict | None = None) -> dict:
        """发送命令到 Worker 并等待 JSON 响应。"""
        self._ensure_running()
        request = json.dumps({"command": command, "params": params or {}})
        try:
            self.process.stdin.write(request + "\n")
            self.process.stdin.flush()
            response_line = self.process.stdout.readline()
            if not response_line:
                # Worker 意外退出
                stderr = self.process.stderr.read()
                self.process = None
                raise RuntimeError(f"Worker 进程意外退出。stderr: {stderr}")
            return json.loads(response_line)
        except (BrokenPipeError, OSError) as e:
            self.process = None
            raise RuntimeError(f"Worker 通信失败: {e}")

    def shutdown(self):
        if self.process and self.process.poll() is None:
            self.process.stdin.close()
            self.process.wait(timeout=10)
            self.process = None


worker = WorkerProcess(WORKER_EXE)


def _call(command: str, params: dict | None = None) -> str:
    """调用 Worker 并返回格式化的结果字符串。"""
    result = worker.call(command, params)
    if result.get("success"):
        return json.dumps(result.get("data"), ensure_ascii=False, indent=2)
    else:
        error = result.get("error", "未知错误")
        raise RuntimeError(f"Trados Worker 错误: {error}")


# ─── MCP 工具定义 ────────────────────────────────────────────────

@mcp.tool()
def ping() -> str:
    """测试 Trados Worker 是否正常运行。"""
    return _call("ping")


@mcp.tool()
def create_project(
    project_name: str,
    project_folder: str,
    source_language: str,
    target_languages: list[str],
    source_files: list[str] | None = None,
    template_path: str | None = None,
) -> str:
    """创建一个新的 Trados Studio 翻译项目。

    Args:
        project_name: 项目名称
        project_folder: 项目文件夹路径（会自动创建）
        source_language: 源语言代码，如 en-US
        target_languages: 目标语言代码列表，如 ["ru-RU", "zh-CN"]
        source_files: 源文件路径列表（可选，后续也可用 add_files 添加）
        template_path: 项目模板路径 .sdltpl（可选）
    """
    return _call("create_project", {
        "project_name": project_name,
        "project_folder": project_folder,
        "source_language": source_language,
        "target_languages": target_languages,
        "source_files": source_files or [],
        "template_path": template_path,
    })


@mcp.tool()
def open_project(project_path: str) -> str:
    """打开已有的 Trados 翻译项目。

    Args:
        project_path: .sdlproj 文件路径，或包含 .sdlproj 的目录路径
    """
    return _call("open_project", {"project_path": project_path})


@mcp.tool()
def add_files(project_path: str, files: list[str]) -> str:
    """向项目添加源文件。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        files: 要添加的源文件路径列表
    """
    return _call("add_files", {"project_path": project_path, "files": files})


@mcp.tool()
def add_tm(
    project_path: str,
    tm_path: str,
    perform_update: bool = True,
    perform_concordance: bool = True,
    penalty: int = 0,
) -> str:
    """向项目添加翻译记忆库（TM）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        tm_path: .sdltm 翻译记忆库文件路径
        perform_update: 是否允许更新 TM（默认 True）
        perform_concordance: 是否允许术语搜索（默认 True）
        penalty: TM 罚分（0=无罚分）
    """
    return _call("add_tm", {
        "project_path": project_path,
        "tm_path": tm_path,
        "perform_update": perform_update,
        "perform_concordance": perform_concordance,
        "penalty": penalty,
    })


@mcp.tool()
def run_task(
    project_path: str,
    task_id: str,
    target_language: str | None = None,
) -> str:
    """运行指定的自动任务。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        task_id: 任务 ID，可选值：
            - Scan: 扫描文件
            - ConvertToTranslatableFormat: 转换为可翻译格式
            - CopyToTargetLanguages: 复制到目标语言
            - PerfectMatch: Perfect Match
            - AnalyzeFiles: 分析/字数统计
            - PreTranslateFiles: 预翻译
            - GenerateTargetTranslations: 生成目标文件
            - UpdateMainTranslationMemories: 更新主 TM
            - PopulateProjectTranslationMemories: 填充项目 TM
            - ExportFiles: 导出文件
            - VerifyFiles: QA 验证
            - WordCount: 字数统计
            - PseudoTranslateFiles: 伪翻译
        target_language: 目标语言代码（可选，默认处理所有目标语言）
    """
    return _call("run_task", {
        "project_path": project_path,
        "task_id": task_id,
        "target_language": target_language,
    })


@mcp.tool()
def analyze_files(
    project_path: str,
    target_language: str | None = None,
) -> str:
    """对项目执行完整的准备+分析流程（Scan → Convert → Copy → Analyze）。
    返回各匹配类别的字数/片段数统计。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选）
    """
    return _call("analyze_files", {
        "project_path": project_path,
        "target_language": target_language,
    })


@mcp.tool()
def pre_translate(
    project_path: str,
    target_language: str | None = None,
    min_match_score: int = 75,
    prepare_first: bool = True,
) -> str:
    """对项目执行预翻译。

    会调用项目中所有已注册的翻译提供者（TM、PerfectMatch、OpenAI Provider 等），
    按 cascade 顺序填充译文。`min_match_score` 控制 TM 模糊匹配阈值；
    AI Provider 的命中分数由 `add_openai_provider` 的 `ai_match_score` 单独控制。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选）
        min_match_score: 最低 TM 匹配分数（默认 75）
        prepare_first: 是否先执行准备步骤 Scan/Convert/Copy（默认 True）
    """
    return _call("pre_translate", {
        "project_path": project_path,
        "target_language": target_language,
        "min_match_score": min_match_score,
        "prepare_first": prepare_first,
    })


@mcp.tool()
def generate_target(
    project_path: str,
    target_language: str | None = None,
) -> str:
    """生成最终目标语言翻译文件。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选）
    """
    return _call("generate_target", {
        "project_path": project_path,
        "target_language": target_language,
    })


@mcp.tool()
def update_tm(
    project_path: str,
    target_language: str | None = None,
    field_values: dict[str, str] | None = None,
) -> str:
    """将项目翻译回写更新到主翻译记忆库。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选）
        field_values: 字段值字典，仅应用于本次回写的新增条目（可选）。
                      例如 {"Product": "PIMC"} 会为新写入的 TU 添加 Product 字段值，
                      不影响 TM 中已有的历史条目。字段类型为 List (SinglePicklist)。
    """
    return _call("update_tm", {
        "project_path": project_path,
        "target_language": target_language,
        "field_values": field_values,
    })


@mcp.tool()
def get_project_stats(project_path: str) -> str:
    """获取项目分析统计信息（各匹配类别的字数和片段数）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
    """
    return _call("get_project_stats", {"project_path": project_path})


@mcp.tool()
def export_analysis_report(project_path: str) -> str:
    """导出完整的 Trados 分析报告数据（JSON 格式）。
    返回项目元数据、TM 列表、每个目标语言的 10 类匹配统计（含跨文件重复、字符数、百分比、
    可替换元素）以及每文件明细统计。用于生成 WC_en.xlsx 等分析报告。

    Args:
        project_path: .sdlproj 文件路径或项目目录
    """
    return _call("export_analysis_report", {"project_path": project_path})


@mcp.tool()
def list_project_files(
    project_path: str,
    target_language: str | None = None,
) -> str:
    """列出项目中的源文件和目标文件。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选，默认列出所有语言）
    """
    return _call("list_project_files", {
        "project_path": project_path,
        "target_language": target_language,
    })


# ─── TM 管理工具 ─────────────────────────────────────────────────

@mcp.tool()
def create_tm(
    tm_path: str,
    source_language: str,
    target_language: str,
    description: str = "",
) -> str:
    """创建新的文件型翻译记忆库（.sdltm）。

    Args:
        tm_path: TM 文件保存路径（.sdltm）
        source_language: 源语言代码，如 en-US
        target_language: 目标语言代码，如 ru-RU
        description: TM 描述（可选）
    """
    return _call("create_tm", {
        "tm_path": tm_path,
        "source_language": source_language,
        "target_language": target_language,
        "description": description,
    })


@mcp.tool()
def import_tmx(tm_path: str, tmx_path: str) -> str:
    """将 TMX 文件导入到翻译记忆库。

    Args:
        tm_path: 目标 .sdltm 文件路径
        tmx_path: 要导入的 .tmx 文件路径
    """
    return _call("import_tmx", {"tm_path": tm_path, "tmx_path": tmx_path})


@mcp.tool()
def export_tmx(tm_path: str, output_path: str) -> str:
    """从翻译记忆库导出 TMX 文件。

    Args:
        tm_path: 源 .sdltm 文件路径
        output_path: 输出 .tmx 文件路径
    """
    return _call("export_tmx", {"tm_path": tm_path, "output_path": output_path})


@mcp.tool()
def search_tm(
    tm_path: str,
    text: str,
    mode: str = "normal",
    min_score: int = 70,
    max_results: int = 10,
) -> str:
    """搜索翻译记忆库。

    Args:
        tm_path: .sdltm 文件路径
        text: 要搜索的文本
        mode: 搜索模式，"normal"（常规）或 "concordance"（片段搜索）
        min_score: 最低匹配分数（默认 70）
        max_results: 最大结果数（默认 10）
    """
    return _call("search_tm", {
        "tm_path": tm_path,
        "text": text,
        "mode": mode,
        "min_score": min_score,
        "max_results": max_results,
    })


@mcp.tool()
def add_tm_field(
    tm_path: str,
    field_name: str,
    field_type: str = "List",
    values: list[str] | None = None,
) -> str:
    """向翻译记忆库添加自定义字段。

    Args:
        tm_path: .sdltm 文件路径
        field_name: 字段名称
        field_type: 字段类型，可选值：Text, List, MultiList, Integer, DateTime, MultiText（默认 List）
        values: 字段值列表（仅 List/MultiList 类型需要，如 ["PIMC", "Other"]）
    """
    return _call("add_tm_field", {
        "tm_path": tm_path,
        "field_name": field_name,
        "field_type": field_type,
        "values": values or [],
    })


# ─── 文件/TM 移除 ───────────────────────────────────────────────

@mcp.tool()
def remove_file(
    project_path: str,
    file_ids: list[str] | None = None,
    file_names: list[str] | None = None,
) -> str:
    """从项目中移除源文件。file_ids 与 file_names 至少提供一个。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        file_ids: 文件 GUID 列表（可选）
        file_names: 文件名列表（可选）
    """
    return _call("remove_file", {
        "project_path": project_path,
        "file_ids": file_ids or [],
        "file_names": file_names or [],
    })


@mcp.tool()
def remove_tm(project_path: str, tm_path: str) -> str:
    """从项目中移除 TM（按路径匹配）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        tm_path: 要移除的 .sdltm 文件路径
    """
    return _call("remove_tm", {"project_path": project_path, "tm_path": tm_path})


# ─── PerfectMatch ───────────────────────────────────────────────

@mcp.tool()
def apply_perfectmatch(
    project_path: str,
    target_language: str | None = None,
) -> str:
    """运行 PerfectMatch 任务（需预先挂载 Previous Translation 参考文件）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码（可选）
    """
    return _call("apply_perfectmatch", {
        "project_path": project_path,
        "target_language": target_language,
    })


@mcp.tool()
def pre_translate_with_perfectmatch(
    project_path: str,
    reference_files: list[str],
    target_language: str | None = None,
) -> str:
    """挂载参考双语文件（Previous Translation Provider）并运行 PerfectMatch。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        reference_files: 已翻译的 SDLXLIFF 双语文件路径列表
        target_language: 目标语言代码（可选，默认应用到所有目标语言）
    """
    return _call("pre_translate_with_perfectmatch", {
        "project_path": project_path,
        "reference_files": reference_files,
        "target_language": target_language,
    })


# ─── 报告导出 ───────────────────────────────────────────────────

@mcp.tool()
def export_report(
    project_path: str,
    report_type: str,
    output_folder: str,
    format: str = "Xml",
    target_language: str | None = None,
    run_task: bool = True,
) -> str:
    """导出任务报告到文件（Word Count / Translation Count / Analyze / QA / PerfectMatch）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        report_type: 报告类型，可选：word_count, translation_count, analyze, qa, perfectmatch
        output_folder: 报告输出目录
        format: 输出格式 Xml / Html / Excel（默认 Xml）
        target_language: 目标语言代码（可选）
        run_task: 是否先运行对应任务（默认 True）
    """
    return _call("export_report", {
        "project_path": project_path,
        "report_type": report_type,
        "output_folder": output_folder,
        "format": format,
        "target_language": target_language,
        "run_task": run_task,
    })


# ─── Termbase 操作 ──────────────────────────────────────────────

@mcp.tool()
def create_termbase(
    termbase_path: str,
    name: str,
    languages: list[str],
    description: str = "",
    definition_path: str | None = None,
) -> str:
    """创建新的 MultiTerm 术语库（.sdltb）。

    Args:
        termbase_path: 新建 .sdltb 文件路径
        name: 术语库名称
        languages: 语言代码列表，至少 2 个（如 ["en-US", "ru-RU"]）
        description: 描述（可选）
        definition_path: 现有 XDT 模板路径（可选，不提供则自动生成最小 XDT）
    """
    return _call("create_termbase", {
        "termbase_path": termbase_path,
        "name": name,
        "languages": languages,
        "description": description,
        "definition_path": definition_path,
    })


@mcp.tool()
def add_termbase(project_path: str, termbase_path: str) -> str:
    """向项目添加术语库。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        termbase_path: .sdltb 术语库文件路径
    """
    return _call("add_termbase", {
        "project_path": project_path,
        "termbase_path": termbase_path,
    })


@mcp.tool()
def search_termbase(
    termbase_path: str,
    text: str,
    source_lang: str,
    target_lang: str,
    max_results: int = 20,
) -> str:
    """查询术语库。

    Args:
        termbase_path: .sdltb 文件路径
        text: 查询文本
        source_lang: 源语言代码（如 en-US）
        target_lang: 目标语言代码（如 ru-RU）
        max_results: 最大结果数（默认 20）
    """
    return _call("search_termbase", {
        "termbase_path": termbase_path,
        "text": text,
        "source_lang": source_lang,
        "target_lang": target_lang,
        "max_results": max_results,
    })


@mcp.tool()
def import_terms_from_excel(
    termbase_path: str,
    excel_path: str,
    source_column: str,
    target_column: str,
    source_lang: str,
    target_lang: str,
    definition_column: str | None = None,
    start_row: int = 2,
    sheet_name: str | None = None,
) -> str:
    """从 Excel 批量导入术语到 termbase。

    Args:
        termbase_path: .sdltb 文件路径
        excel_path: .xlsx 文件路径
        source_column: 源术语所在列（字母 "A" 或数字 1）
        target_column: 目标术语所在列
        source_lang: 源语言代码（如 en-US）
        target_lang: 目标语言代码（如 ru-RU）
        definition_column: 定义/描述所在列（可选）
        start_row: 数据起始行（默认 2，跳过表头）
        sheet_name: 工作表名称（可选，默认第一个）
    """
    return _call("import_terms_from_excel", {
        "termbase_path": termbase_path,
        "excel_path": excel_path,
        "source_column": source_column,
        "target_column": target_column,
        "source_lang": source_lang,
        "target_lang": target_lang,
        "definition_column": definition_column,
        "start_row": start_row,
        "sheet_name": sheet_name,
    })


# ─── OpenAI Provider for Trados Studio 集成 ─────────────────────


@mcp.tool()
def add_openai_provider(
    project_path: str,
    connection_name: str,
    prompt_name: str | None = None,
    target_language: str | None = None,
    penalty: int = 0,
    placement: str = "append",
    ai_match_score: int = 75,
    use_terminology_provider: bool = False,
    ignore_translated: bool = True,
    include_tags: bool = True,
    replace: bool = True,
) -> str:
    """将 OpenAI Provider for Trados Studio 注册为项目的翻译提供者。

    依赖：本机已安装 OpenAI Provider for Trados Studio 插件，且已在 Studio UI 中配置好
    至少一个 Connection（含 endpoint/model/api_key）。本工具按 connection_name 引用该
    Connection，API Key 由本工具从 Connections.xml 读取并写入 Windows 凭据管理器，
    不会经过 MCP 调用方。

    pre_translate 任务会按 cascade 顺序自动调用本 Provider 填充 TM 未命中段。
    若项目中已存在同 scheme 的 Provider，replace=true 时会先移除再添加（默认）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        connection_name: Studio 中已配置 Connection 的 Name（如 "gpt-5.4"、"claude-opus-4-6"）
        prompt_name: 可选。Studio 中已配置 Prompt 的 Name；None 时构造默认 Prompt
        target_language: 可选。仅作语义标识，不影响 cascade 注册（项目级共享）
        penalty: TM 罚分（0=无罚分），影响该 Provider 在 cascade 中的命中分数
        placement: "append"（cascade 末尾，AI 兜底）或 "prepend"（cascade 起始）
        ai_match_score: AI Provider 命中时返回的分数（默认 75）
        use_terminology_provider: 是否启用术语库辅助（默认 False）
        ignore_translated: 是否忽略已翻译段（默认 True）
        include_tags: 是否在翻译中保留标签（默认 True）
        replace: 检测到同 scheme 的 entry 时先移除再添加（默认 True）
    """
    return _call("add_openai_provider", {
        "project_path": project_path,
        "connection_name": connection_name,
        "prompt_name": prompt_name,
        "target_language": target_language,
        "penalty": penalty,
        "placement": placement,
        "ai_match_score": ai_match_score,
        "use_terminology_provider": use_terminology_provider,
        "ignore_translated": ignore_translated,
        "include_tags": include_tags,
        "replace": replace,
    })


@mcp.tool()
def list_translation_providers(project_path: str) -> str:
    """列出项目中已注册的所有翻译提供者（TM、PerfectMatch、OpenAI Provider 等）。

    返回每个 entry 的 uri、scheme、isAi 标志、performUpdate / performNormalSearch /
    performConcordanceSearch 配置以及 penalty 值。用于在 add/remove 操作前后做诊断。

    Args:
        project_path: .sdlproj 文件路径或项目目录
    """
    return _call("list_translation_providers", {
        "project_path": project_path,
    })


@mcp.tool()
def remove_translation_provider(
    project_path: str,
    uri: str | None = None,
    scheme: str | None = None,
) -> str:
    """从项目中移除指定的翻译提供者。

    `uri` 与 `scheme` 至少传一个。
    - 传 `uri` 时按完整 URI 字符串匹配
    - 传 `scheme` 时按 URI 协议名匹配（如 "tradoscopilotopenai" 移除所有 OpenAI Provider）

    若移除的是 OpenAI Provider，会同时清理对应的 Windows 凭据。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        uri: 完整 URI 字符串（精确匹配）
        scheme: URI 协议名（按协议批量移除）
    """
    if not uri and not scheme:
        raise ValueError("必须提供 uri 或 scheme 至少一个")
    return _call("remove_translation_provider", {
        "project_path": project_path,
        "uri": uri,
        "scheme": scheme,
    })


@mcp.tool()
def translate_sdlxliff_with_openai(
    sdlxliff_path: str,
    source_language: str,
    target_language: str,
    connection_name: str,
    tm_path: str | None = None,
    prompt_name: str | None = None,
    ai_match_score: int = 75,
    min_match_score: int = 75,
    keep_temp_project: bool = False,
    output_suffix: str | None = None,
) -> str:
    """单文件模式：直接对一个 SDLXLIFF 文件用 OpenAI Provider 翻译，无需手工创建 Trados 项目。

    内部工作流：建临时项目 → 加 SDLXLIFF → 加 TM（可选）→ 加 OpenAI Provider →
    pre_translate → 取出译文 SDLXLIFF → 默认清理临时项目。

    依赖：本机已安装 OpenAI Provider for Trados Studio 插件，且已在 Studio UI 中
    配置过至少一个 Connection。

    Args:
        sdlxliff_path: 待翻译的 .sdlxliff 文件绝对路径
        source_language: 源语言代码（如 "zh-CN"）
        target_language: 目标语言代码（如 "ru-RU"）
        connection_name: Studio 中已配置 Connection 的 Name
        tm_path: 可选。.sdltm 翻译记忆库路径（命中段优先复用 TM）
        prompt_name: 可选。Studio 中已配置 Prompt 的 Name
        ai_match_score: AI Provider 命中时返回的分数
        min_match_score: TM 模糊匹配阈值（默认 75）
        keep_temp_project: True 保留临时项目供调试（默认 False）
        output_suffix: 可选。指定时输出文件加后缀（如 "_translated"）；
                       None 则覆盖原 sdlxliff
    """
    return _call("translate_sdlxliff_with_openai", {
        "sdlxliff_path": sdlxliff_path,
        "source_language": source_language,
        "target_language": target_language,
        "connection_name": connection_name,
        "tm_path": tm_path,
        "prompt_name": prompt_name,
        "ai_match_score": ai_match_score,
        "min_match_score": min_match_score,
        "keep_temp_project": keep_temp_project,
        "output_suffix": output_suffix,
    })


@mcp.tool()
def run_qa_check(
    project_path: str,
    target_language: str | None = None,
) -> str:
    """运行 Trados QA 验证器（标签/数字/术语一致性等）并返回结构化结果。

    底层调用 VerifyFiles 自动任务。返回中含按 level 分组的统计（Information/
    Warning/Error）和每条消息（含 source/file/message/exception）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码(可选)。不传则验证所有目标语言文件
    """
    return _call("run_qa_check", {
        "project_path": project_path,
        "target_language": target_language,
    })


@mcp.tool()
def bilingual_export(
    project_path: str,
    target_language: str | None = None,
    output_folder: str | None = None,
    file_name_prefix: str | None = None,
    overwrite: bool = True,
) -> str:
    """导出双语审校 Word 文档（.docx）。

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码(可选)。不传则导出所有目标语言
        output_folder: 输出目录(可选)。默认为 {project}\\BilingualReview
        file_name_prefix: 生成文件名前缀(可选)
        overwrite: 是否覆盖已存在的导出文件，默认 True
    """
    return _call("bilingual_export", {
        "project_path": project_path,
        "target_language": target_language,
        "output_folder": output_folder,
        "file_name_prefix": file_name_prefix,
        "overwrite": overwrite,
    })


@mcp.tool()
def bilingual_import(
    project_path: str,
    target_language: str | None = None,
    review_folder: str | None = None,
    mappings: list[dict] | None = None,
) -> str:
    """导入审校后的双语 Word 文档，回灌到 SDLXLIFF。

    两种使用方式：
    (1) 自动扫描：不传 mappings，工具按文件名前缀匹配 review_folder 下的 .docx
        到项目内 .sdlxliff（review_folder 默认 {project}\\BilingualReview）。
    (2) 显式映射：传 mappings=[{"docx": "...", "sdlxliff": "..."}, ...]

    Args:
        project_path: .sdlproj 文件路径或项目目录
        target_language: 目标语言代码(可选)
        review_folder: 审校文档所在目录（仅自动扫描模式下使用）
        mappings: 显式映射列表 [{"docx": <审校.docx>, "sdlxliff": <项目内.sdlxliff>}]
    """
    return _call("bilingual_import", {
        "project_path": project_path,
        "target_language": target_language,
        "review_folder": review_folder,
        "mappings": mappings,
    })


@mcp.tool()
def merge_tms(
    source_tms: list[str],
    target_tm: str,
    batch_size: int = 100,
    overwrite_existing: bool = False,
) -> str:
    """合并多个源 TM 到一个目标 TM。

    所有源 TM 必须与目标 TM 同语言对。目标 TM 须预先用 create_tm 创建。

    Args:
        source_tms: 源 .sdltm 文件路径列表
        target_tm: 目标 .sdltm 文件路径（须已存在）
        batch_size: 每批读取的 TU 数量，默认 100
        overwrite_existing: 目标 TM 中已存在的 TU 是否覆盖，默认 False（保留原值）
    """
    return _call("merge_tms", {
        "source_tms": source_tms,
        "target_tm": target_tm,
        "batch_size": batch_size,
        "overwrite_existing": overwrite_existing,
    })


@mcp.tool()
def tm_filter_search(
    tm_path: str,
    source_contains: str | None = None,
    target_contains: str | None = None,
    source_regex: str | None = None,
    target_regex: str | None = None,
    created_after: str | None = None,
    created_before: str | None = None,
    changed_after: str | None = None,
    changed_before: str | None = None,
    created_by: str | None = None,
    changed_by: str | None = None,
    field_equals: dict | None = None,
    batch_size: int = 100,
    max_results: int = 200,
) -> str:
    """按多维过滤条件搜索 TM 中的 TU。

    所有过滤条件 AND 组合。日期字段接受 ISO 8601 字符串（如 2026-01-15 或
    2026-01-15T08:30:00Z）。field_equals 是自定义字段名→值的字典，
    值用子串匹配（大小写不敏感）。

    Args:
        tm_path: .sdltm 文件路径
        source_contains: 源文本子串过滤（大小写不敏感）
        target_contains: 译文子串过滤
        source_regex: 源文本正则
        target_regex: 译文正则
        created_after / created_before: 创建时间区间（ISO 8601）
        changed_after / changed_before: 修改时间区间
        created_by / changed_by: 用户名精确匹配
        field_equals: 自定义字段过滤 {field_name: value_substring}
        batch_size: 每批读取的 TU 数量
        max_results: 返回结果上限，默认 200
    """
    return _call("tm_filter_search", {
        "tm_path": tm_path,
        "source_contains": source_contains,
        "target_contains": target_contains,
        "source_regex": source_regex,
        "target_regex": target_regex,
        "created_after": created_after,
        "created_before": created_before,
        "changed_after": changed_after,
        "changed_before": changed_before,
        "created_by": created_by,
        "changed_by": changed_by,
        "field_equals": field_equals,
        "batch_size": batch_size,
        "max_results": max_results,
    })


@mcp.tool()
def delete_tm_entries(
    tm_path: str,
    dry_run: bool = True,
    source_contains: str | None = None,
    target_contains: str | None = None,
    source_regex: str | None = None,
    target_regex: str | None = None,
    created_after: str | None = None,
    created_before: str | None = None,
    changed_after: str | None = None,
    changed_before: str | None = None,
    created_by: str | None = None,
    changed_by: str | None = None,
    field_equals: dict | None = None,
    batch_size: int = 100,
) -> str:
    """按过滤条件删除 TM 中的 TU。

    默认 dry_run=True 仅统计不实际删除。确认后传 dry_run=False 执行删除。
    过滤参数与 tm_filter_search 一致。

    Args:
        tm_path: .sdltm 文件路径
        dry_run: 默认 True，仅返回匹配数量和样例；False 才会真删
        其余参数: 见 tm_filter_search
    """
    return _call("delete_tm_entries", {
        "tm_path": tm_path,
        "dry_run": dry_run,
        "source_contains": source_contains,
        "target_contains": target_contains,
        "source_regex": source_regex,
        "target_regex": target_regex,
        "created_after": created_after,
        "created_before": created_before,
        "changed_after": changed_after,
        "changed_before": changed_before,
        "created_by": created_by,
        "changed_by": changed_by,
        "field_equals": field_equals,
        "batch_size": batch_size,
    })


@mcp.tool()
def export_tmx_with_filter(
    tm_path: str,
    output_path: str,
    source_contains: str | None = None,
    target_contains: str | None = None,
    source_regex: str | None = None,
    target_regex: str | None = None,
    created_after: str | None = None,
    created_before: str | None = None,
    changed_after: str | None = None,
    changed_before: str | None = None,
    created_by: str | None = None,
    changed_by: str | None = None,
    field_equals: dict | None = None,
    batch_size: int = 100,
) -> str:
    """带过滤条件导出 TMX。只导出匹配过滤条件的 TU。

    实现机制：临时 TM 收集匹配 TU → 标准 TMX 导出器 → 清理临时文件。
    过滤参数与 tm_filter_search 一致。

    Args:
        tm_path: 源 .sdltm 文件路径
        output_path: 输出 .tmx 文件路径
        其余参数: 见 tm_filter_search
    """
    return _call("export_tmx_with_filter", {
        "tm_path": tm_path,
        "output_path": output_path,
        "source_contains": source_contains,
        "target_contains": target_contains,
        "source_regex": source_regex,
        "target_regex": target_regex,
        "created_after": created_after,
        "created_before": created_before,
        "changed_after": changed_after,
        "changed_before": changed_before,
        "created_by": created_by,
        "changed_by": changed_by,
        "field_equals": field_equals,
        "batch_size": batch_size,
    })


@mcp.tool()
def export_termbase_to_excel(
    termbase_path: str,
    output_path: str,
    languages: list[str] | None = None,
) -> str:
    """把 .sdltb 术语库导出到 .xlsx。

    每个 entry 一行；每种语言一列；同 entry 内多个 term 用 " | " 连接。

    Args:
        termbase_path: .sdltb 文件路径
        output_path: 输出 .xlsx 文件路径
        languages: 仅导出指定语言代码（如 ["zh-CN","en-US"]）；None 导出全部
    """
    return _call("export_termbase_to_excel", {
        "termbase_path": termbase_path,
        "output_path": output_path,
        "languages": languages or [],
    })


@mcp.tool()
def add_tu(
    tm_path: str,
    source_text: str,
    target_text: str,
    overwrite_existing: bool = False,
) -> str:
    """向 TM 添加一条 TU（纯文本，无格式标签）。

    Args:
        tm_path: .sdltm 文件路径
        source_text: 源文本
        target_text: 译文文本
        overwrite_existing: 若同源文已存在，是否覆盖
    """
    return _call("add_tu", {
        "tm_path": tm_path,
        "source_text": source_text,
        "target_text": target_text,
        "overwrite_existing": overwrite_existing,
    })


@mcp.tool()
def update_tu(
    tm_path: str,
    resource_id: str,
    source_text: str | None = None,
    target_text: str | None = None,
) -> str:
    """按 ResourceId 更新 TM 中已存在 TU 的源/译文。

    用 tm_filter_search 拿到 resourceId 后调用本工具。

    Args:
        tm_path: .sdltm 文件路径
        resource_id: TU 的 ResourceId（整数字符串）
        source_text: 新源文（可选；不传不改）
        target_text: 新译文（可选；不传不改）
    """
    return _call("update_tu", {
        "tm_path": tm_path,
        "resource_id": resource_id,
        "source_text": source_text,
        "target_text": target_text,
    })


@mcp.tool()
def delete_tu(tm_path: str, resource_id: str) -> str:
    """按 ResourceId 删除 TM 中单条 TU。

    Args:
        tm_path: .sdltm 文件路径
        resource_id: TU 的 ResourceId（整数字符串）
    """
    return _call("delete_tu", {
        "tm_path": tm_path,
        "resource_id": resource_id,
    })


@mcp.tool()
def alignment(
    tm_path: str,
    pairs: list[dict] | None = None,
    source_file: str | None = None,
    target_file: str | None = None,
    batch_size: int = 100,
) -> str:
    """把原文/译文对齐结果作为 TU 批量写入目标 TM。Origin 标记为 Alignment。

    输入二选一：
    (1) pairs = [{"source": "...", "target": "..."}, ...]
    (2) source_file + target_file: 两个 .txt 文件，按行 1:1 对齐

    Args:
        tm_path: .sdltm 文件路径（须已存在）
        pairs: 对齐对列表
        source_file: 源文本 .txt（一行一段）
        target_file: 译文 .txt（一行一段）
        batch_size: 每批写入 TU 数量
    """
    return _call("alignment", {
        "tm_path": tm_path,
        "pairs": pairs,
        "source_file": source_file,
        "target_file": target_file,
        "batch_size": batch_size,
    })


# ─── 入口 ────────────────────────────────────────────────────────

if __name__ == "__main__":
    mcp.run(transport="stdio")
