using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradosWorker
{
    // ─── JSON 协议模型 ───────────────────────────────────────────
    public class CommandRequest
    {
        [JsonPropertyName("command")]
        public string Command { get; set; }

        [JsonPropertyName("params")]
        public JsonElement Params { get; set; }
    }

    public class CommandResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("data")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object Data { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Error { get; set; }
    }

    // ─── 主程序 ─────────────────────────────────────────────────
    class Program
    {
        public static readonly string StudioPath =
            @"C:\Program Files (x86)\Trados\Trados Studio\Studio18";
        public static readonly string MultiTermPath =
            @"C:\Program Files (x86)\Trados\MultiTerm\MultiTerm18";

        private static readonly string[] SearchPaths =
        {
            StudioPath,
            MultiTermPath,
        };

        static Program()
        {
            // 注册程序集解析器：自动从 Trados / MultiTerm 安装目录加载缺失的 DLL
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                var assemblyName = new AssemblyName(args.Name).Name;
                foreach (var basePath in SearchPaths)
                {
                    var dllPath = Path.Combine(basePath, assemblyName + ".dll");
                    if (File.Exists(dllPath))
                        return Assembly.LoadFrom(dllPath);
                }
                return null;
            };
        }

        static void Main(string[] args)
        {
            // 强制 stdin/stdout/stderr 使用 UTF-8，避免 Windows 中文系统下 CP936 与 JSON 互相破坏
            Console.InputEncoding = new System.Text.UTF8Encoding(false);
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);

            // 标准错误用于日志，标准输出只用于 JSON 响应
            Console.Error.WriteLine("[TradosWorker] Started. Waiting for commands on stdin...");

            string line;
            while ((line = Console.ReadLine()) != null)
            {
                line = line.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                CommandResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<CommandRequest>(line);
                    response = HandleCommand(request);
                }
                catch (Exception ex)
                {
                    response = new CommandResponse
                    {
                        Success = false,
                        Error = $"解析命令失败: {ex.Message}"
                    };
                }

                var json = JsonSerializer.Serialize(response, new JsonSerializerOptions
                {
                    WriteIndented = false,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                });
                Console.WriteLine(json);
                Console.Out.Flush();
            }

            Console.Error.WriteLine("[TradosWorker] stdin closed. Exiting.");
        }

        static CommandResponse HandleCommand(CommandRequest request)
        {
            try
            {
                switch (request.Command?.ToLowerInvariant())
                {
                    case "ping":
                        return Commands.Ping();
                    case "create_project":
                        return Commands.CreateProject(request.Params);
                    case "open_project":
                        return Commands.OpenProject(request.Params);
                    case "add_files":
                        return Commands.AddFiles(request.Params);
                    case "add_tm":
                        return Commands.AddTm(request.Params);
                    case "run_task":
                        return Commands.RunTask(request.Params);
                    case "analyze_files":
                        return Commands.AnalyzeFiles(request.Params);
                    case "pre_translate":
                        return Commands.PreTranslate(request.Params);
                    case "generate_target":
                        return Commands.GenerateTarget(request.Params);
                    case "update_tm":
                        return Commands.UpdateTm(request.Params);
                    case "get_project_stats":
                        return Commands.GetProjectStats(request.Params);
                    case "list_project_files":
                        return Commands.ListProjectFiles(request.Params);
                    case "create_tm":
                        return Commands.CreateTm(request.Params);
                    case "import_tmx":
                        return Commands.ImportTmx(request.Params);
                    case "export_tmx":
                        return Commands.ExportTmx(request.Params);
                    case "search_tm":
                        return Commands.SearchTm(request.Params);
                    case "add_tm_field":
                        return Commands.AddTmField(request.Params);
                    case "export_analysis_report":
                        return Commands.ExportAnalysisReport(request.Params);
                    case "remove_file":
                        return Commands.RemoveFile(request.Params);
                    case "remove_tm":
                        return Commands.RemoveTm(request.Params);
                    case "apply_perfectmatch":
                        return Commands.ApplyPerfectMatch(request.Params);
                    case "export_report":
                        return Commands.ExportReport(request.Params);
                    case "pre_translate_with_perfectmatch":
                        return Commands.PreTranslateWithPerfectMatch(request.Params);
                    case "create_termbase":
                        return Commands.CreateTermbase(request.Params);
                    case "add_termbase":
                        return Commands.AddTermbase(request.Params);
                    case "search_termbase":
                        return Commands.SearchTermbase(request.Params);
                    case "import_terms_from_excel":
                        return Commands.ImportTermsFromExcel(request.Params);
                    case "add_openai_provider":
                        return Commands.AddOpenAIProvider(request.Params);
                    case "list_translation_providers":
                        return Commands.ListTranslationProviders(request.Params);
                    case "remove_translation_provider":
                        return Commands.RemoveTranslationProvider(request.Params);
                    case "translate_sdlxliff_with_openai":
                        return Commands.TranslateSdlxliffWithOpenAI(request.Params);
                    case "run_qa_check":
                        return Commands.RunQaCheck(request.Params);
                    case "bilingual_export":
                        return Commands.BilingualExport(request.Params);
                    case "bilingual_import":
                        return Commands.BilingualImport(request.Params);
                    case "merge_tms":
                        return Commands.MergeTms(request.Params);
                    case "tm_filter_search":
                        return Commands.TmFilterSearch(request.Params);
                    case "delete_tm_entries":
                        return Commands.DeleteTmEntries(request.Params);
                    case "export_tmx_with_filter":
                        return Commands.ExportTmxWithFilter(request.Params);
                    case "export_termbase_to_excel":
                        return Commands.ExportTermbaseToExcel(request.Params);
                    case "add_tu":
                        return Commands.AddTu(request.Params);
                    case "update_tu":
                        return Commands.UpdateTu(request.Params);
                    case "delete_tu":
                        return Commands.DeleteTu(request.Params);
                    case "alignment":
                        return Commands.Alignment(request.Params);
                    default:
                        return new CommandResponse
                        {
                            Success = false,
                            Error = $"未知命令: {request.Command}"
                        };
                }
            }
            catch (Exception ex)
            {
                return new CommandResponse
                {
                    Success = false,
                    Error = $"[{request.Command}] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"
                };
            }
        }
    }
}
