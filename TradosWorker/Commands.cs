using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Sdl.Core.Globalization;
using Sdl.Core.Settings;
using Sdl.LanguagePlatform.Core;
using Sdl.LanguagePlatform.Core.Tokenization;
using Sdl.LanguagePlatform.TranslationMemory;
using Sdl.LanguagePlatform.TranslationMemoryApi;
using Sdl.ProjectAutomation.Core;
using Sdl.ProjectAutomation.FileBased;
using Sdl.ProjectAutomation.Settings;

namespace TradosWorker
{
    /// <summary>
    /// 所有 Trados SDK 命令的实现。
    /// 每个方法接收 JsonElement 参数，返回 CommandResponse。
    /// </summary>
    public static class Commands
    {
        // 缓存已打开的项目，避免反复加载
        private static readonly Dictionary<string, FileBasedProject> OpenProjects
            = new Dictionary<string, FileBasedProject>(StringComparer.OrdinalIgnoreCase);

        // ─── 辅助方法 ──────────────────────────────────────────

        private static string GetString(JsonElement p, string key)
        {
            if (p.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                return val.GetString();
            return null;
        }

        private static string RequireString(JsonElement p, string key)
        {
            var v = GetString(p, key);
            if (string.IsNullOrEmpty(v))
                throw new ArgumentException($"缺少必填参数: {key}");
            return v;
        }

        private static int GetInt(JsonElement p, string key, int defaultValue)
        {
            if (p.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.Number)
                return val.GetInt32();
            return defaultValue;
        }

        private static bool GetBool(JsonElement p, string key, bool defaultValue)
        {
            if (p.TryGetProperty(key, out var val))
            {
                if (val.ValueKind == JsonValueKind.True) return true;
                if (val.ValueKind == JsonValueKind.False) return false;
            }
            return defaultValue;
        }

        private static string[] GetStringArray(JsonElement p, string key)
        {
            if (p.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.Array)
                return val.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString())
                    .ToArray();
            return Array.Empty<string>();
        }

        private static Language MakeLanguage(string code)
        {
            return new Language(CultureInfo.GetCultureInfo(code));
        }

        /// <summary>获取或打开项目（带缓存）</summary>
        private static FileBasedProject GetProject(string projectPath)
        {
            // 标准化路径
            projectPath = Path.GetFullPath(projectPath);

            if (OpenProjects.TryGetValue(projectPath, out var cached))
                return cached;

            FileBasedProject project;
            if (projectPath.EndsWith(".sdlproj", StringComparison.OrdinalIgnoreCase))
            {
                project = new FileBasedProject(projectPath);
            }
            else
            {
                // 如果传的是目录，尝试找 .sdlproj 文件
                var sdlproj = Directory.GetFiles(projectPath, "*.sdlproj").FirstOrDefault();
                if (sdlproj == null)
                    throw new FileNotFoundException($"在 {projectPath} 中找不到 .sdlproj 文件");
                project = new FileBasedProject(sdlproj);
            }

            OpenProjects[projectPath] = project;
            return project;
        }

        /// <summary>运行自动任务并返回状态信息</summary>
        private static object RunAutoTask(FileBasedProject project, Guid[] fileIds, string taskTemplateId)
        {
            var task = project.RunAutomaticTask(fileIds, taskTemplateId);
            var messages = task.Messages?.Select(m => new
            {
                level = m.Level.ToString(),
                message = m.Message
            }).ToArray();

            return new
            {
                taskId = taskTemplateId,
                status = task.Status.ToString(),
                messages = messages
            };
        }

        /// <summary>获取指定目标语言的文件 ID</summary>
        private static Guid[] GetTargetFileIds(FileBasedProject project, string targetLang = null)
        {
            if (!string.IsNullOrEmpty(targetLang))
            {
                var files = project.GetTargetLanguageFiles(MakeLanguage(targetLang));
                return files.Select(f => f.Id).ToArray();
            }

            // 所有目标语言
            var info = project.GetProjectInfo();
            var allIds = new List<Guid>();
            foreach (var lang in info.TargetLanguages)
            {
                var files = project.GetTargetLanguageFiles(lang);
                allIds.AddRange(files.Select(f => f.Id));
            }
            return allIds.ToArray();
        }

        // ─── 命令实现 ──────────────────────────────────────────

        public static CommandResponse Ping()
        {
            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    message = "TradosWorker is alive",
                    tradosPath = Program.StudioPath,
                    multiTermPath = Program.MultiTermPath,
                    timestamp = DateTime.Now.ToString("O")
                }
            };
        }

        /// <summary>
        /// 创建翻译项目。
        /// params: project_name, project_folder, source_language, target_languages[], source_files[]?, template_path?
        /// </summary>
        public static CommandResponse CreateProject(JsonElement p)
        {
            var projectName = RequireString(p, "project_name");
            var projectFolder = RequireString(p, "project_folder");
            var sourceLang = RequireString(p, "source_language");
            var targetLangs = GetStringArray(p, "target_languages");
            var sourceFiles = GetStringArray(p, "source_files");
            var templatePath = GetString(p, "template_path");

            if (targetLangs.Length == 0)
                throw new ArgumentException("至少需要一个目标语言 (target_languages)");

            // 确保目录存在
            Directory.CreateDirectory(projectFolder);

            var projectInfo = new ProjectInfo
            {
                Name = projectName,
                LocalProjectFolder = projectFolder,
                SourceLanguage = MakeLanguage(sourceLang),
                TargetLanguages = targetLangs.Select(MakeLanguage).ToArray()
            };

            FileBasedProject project;
            if (!string.IsNullOrEmpty(templatePath) && File.Exists(templatePath))
            {
                var template = new ProjectTemplateReference(templatePath);
                project = new FileBasedProject(projectInfo, template);
            }
            else
            {
                project = new FileBasedProject(projectInfo);
            }

            // 添加源文件
            if (sourceFiles.Length > 0)
            {
                var existingFiles = sourceFiles.Where(File.Exists).ToArray();
                if (existingFiles.Length > 0)
                    project.AddFiles(existingFiles);
            }

            project.Save();

            // 找到 .sdlproj 文件路径
            var sdlproj = Directory.GetFiles(projectFolder, "*.sdlproj").FirstOrDefault();

            // 缓存
            if (sdlproj != null)
                OpenProjects[Path.GetFullPath(sdlproj)] = project;

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    projectName,
                    projectFolder,
                    sdlprojPath = sdlproj,
                    sourceLang,
                    targetLangs,
                    filesAdded = sourceFiles.Where(File.Exists).Count()
                }
            };
        }

        /// <summary>
        /// 打开已有项目。
        /// params: project_path (.sdlproj 文件或包含它的目录)
        /// </summary>
        public static CommandResponse OpenProject(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var project = GetProject(projectPath);
            var info = project.GetProjectInfo();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    name = info.Name,
                    sourceLanguage = info.SourceLanguage.CultureInfo.Name,
                    targetLanguages = info.TargetLanguages.Select(l => l.CultureInfo.Name).ToArray(),
                    localFolder = info.LocalProjectFolder
                }
            };
        }

        /// <summary>
        /// 向项目添加文件。
        /// params: project_path, files[]
        /// </summary>
        public static CommandResponse AddFiles(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var files = GetStringArray(p, "files");
            if (files.Length == 0)
                throw new ArgumentException("至少需要一个文件 (files)");

            var project = GetProject(projectPath);
            var existing = files.Where(File.Exists).ToArray();
            if (existing.Length > 0)
                project.AddFiles(existing);
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    filesAdded = existing.Length,
                    filesNotFound = files.Except(existing).ToArray()
                }
            };
        }

        /// <summary>
        /// 添加 TM 到项目。
        /// params: project_path, tm_path, perform_update?, perform_concordance?, penalty?
        /// </summary>
        public static CommandResponse AddTm(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var tmPath = RequireString(p, "tm_path");
            var performUpdate = GetBool(p, "perform_update", true);
            var performConcordance = GetBool(p, "perform_concordance", true);
            var penalty = GetInt(p, "penalty", 0);

            var project = GetProject(projectPath);
            var config = project.GetTranslationProviderConfiguration();

            var tmRef = new TranslationProviderReference(tmPath);
            var entry = new TranslationProviderCascadeEntry(
                tmRef,
                performUpdate,
                true,  // performNormalSearch
                performConcordance
            );
            if (penalty > 0)
                entry.Penalty = penalty;

            config.Entries.Add(entry);
            project.UpdateTranslationProviderConfiguration(config);
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    totalTMs = config.Entries.Count
                }
            };
        }

        /// <summary>
        /// 运行指定的自动任务。
        /// params: project_path, task_id, target_language?
        /// task_id 可选值: Scan, ConvertToTranslatableFormat, CopyToTargetLanguages,
        ///   PerfectMatch, AnalyzeFiles, PreTranslateFiles, GenerateTargetTranslations,
        ///   UpdateTranslationMemories, ExportFiles, PseudoTranslateFiles, VerifyFiles, WordCount
        /// </summary>
        public static CommandResponse RunTask(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var taskId = RequireString(p, "task_id");
            var targetLang = GetString(p, "target_language");

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);

            if (fileIds.Length == 0)
                throw new InvalidOperationException("项目中没有目标语言文件，请先添加文件并运行 Scan + ConvertToTranslatableFormat + CopyToTargetLanguages");

            var result = RunAutoTask(project, fileIds, taskId);
            project.Save();

            return new CommandResponse { Success = true, Data = result };
        }

        /// <summary>
        /// 对项目执行完整的准备+分析流程（Scan → Convert → Copy → Analyze）。
        /// params: project_path, target_language?
        /// </summary>
        public static CommandResponse AnalyzeFiles(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");

            var project = GetProject(projectPath);

            // 先用源文件 ID 运行准备任务
            // Scan 前不能按 Translatable 过滤，因为文件在 Scan 前 role 为 Unknown
            var sourceFiles = project.GetSourceLanguageFiles();
            var sourceIds = sourceFiles
                .Select(f => f.Id).ToArray();

            var results = new List<object>();

            // Scan（对所有源文件，包括 Unknown role）
            if (sourceIds.Length > 0)
            {
                results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.Scan));

                // Scan 后刷新，此时 role 已更新，按 Translatable 过滤
                sourceFiles = project.GetSourceLanguageFiles();
                sourceIds = sourceFiles
                    .Where(f => f.Role == FileRole.Translatable)
                    .Select(f => f.Id).ToArray();

                results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.ConvertToTranslatableFormat));
                results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.CopyToTargetLanguages));
            }

            // 获取目标文件 ID
            var fileIds = GetTargetFileIds(project, targetLang);
            if (fileIds.Length > 0)
            {
                results.Add(RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.AnalyzeFiles));
            }

            project.Save();

            // 获取统计
            var stats = GetStatsData(project);

            return new CommandResponse
            {
                Success = true,
                Data = new { tasks = results, statistics = stats }
            };
        }

        /// <summary>
        /// 预翻译项目。
        /// params: project_path, target_language?, min_match_score?, prepare_first?
        /// </summary>
        public static CommandResponse PreTranslate(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");
            var minScore = GetInt(p, "min_match_score", 75);
            var prepareFirst = GetBool(p, "prepare_first", true);

            var project = GetProject(projectPath);
            var results = new List<object>();

            // 如果需要先准备（Scan/Convert/Copy）
            // Scan 前文件 Role=Unknown，不能过滤；Scan 后才能按 Translatable 过滤
            if (prepareFirst)
            {
                var sourceFiles = project.GetSourceLanguageFiles();
                var sourceIds = sourceFiles.Select(f => f.Id).ToArray();

                if (sourceIds.Length > 0)
                {
                    results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.Scan));
                    sourceFiles = project.GetSourceLanguageFiles();
                    sourceIds = sourceFiles
                        .Where(f => f.Role == FileRole.Translatable)
                        .Select(f => f.Id).ToArray();
                    if (sourceIds.Length > 0)
                    {
                        results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.ConvertToTranslatableFormat));
                        results.Add(RunAutoTask(project, sourceIds, AutomaticTaskTemplateIds.CopyToTargetLanguages));
                    }
                }
            }

            // 配置预翻译设置
            var settings = project.GetSettings();
            var translateSettings = settings.GetSettingsGroup<TranslateTaskSettings>();
            translateSettings.MinimumMatchScore.Value = minScore;
            project.UpdateSettings(settings);

            // 运行预翻译
            var fileIds = GetTargetFileIds(project, targetLang);
            if (fileIds.Length > 0)
            {
                results.Add(RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.PreTranslateFiles));
            }

            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new { tasks = results }
            };
        }

        /// <summary>
        /// 生成目标翻译文件。
        /// params: project_path, target_language?
        /// </summary>
        public static CommandResponse GenerateTarget(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);

            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            var result = RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.GenerateTargetTranslations);
            project.Save();

            // 找生成的目标文件路径
            var info = project.GetProjectInfo();
            var targetFolder = Path.Combine(info.LocalProjectFolder, targetLang ?? info.TargetLanguages[0].CultureInfo.Name);
            var targetFiles = Directory.Exists(targetFolder)
                ? Directory.GetFiles(targetFolder, "*.*", System.IO.SearchOption.AllDirectories)
                : Array.Empty<string>();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    task = result,
                    targetFolder,
                    generatedFiles = targetFiles
                }
            };
        }

        /// <summary>
        /// 更新主 TM（将项目翻译回写到 TM）。
        /// params: project_path, target_language?, field_values?
        /// field_values 示例: {"Product": "PIMC"} — 仅为本次回写的 TU 附加字段值
        /// </summary>
        public static CommandResponse UpdateTm(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");

            // 解析可选的 field_values
            Dictionary<string, string> fieldValues = null;
            if (p.TryGetProperty("field_values", out var fvProp) && fvProp.ValueKind == JsonValueKind.Object)
            {
                fieldValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in fvProp.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        fieldValues[prop.Name] = prop.Value.GetString();
                }
                if (fieldValues.Count == 0)
                    fieldValues = null;
            }

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);

            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            // 记录回写开始时间（用于后续筛选新写入的 TU）
            var updateStartTime = DateTime.UtcNow.AddSeconds(-2);

            var result = RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.UpdateMainTranslationMemories);
            project.Save();

            // 如果提供了 field_values，为新写入的 TU 打标签
            int taggedCount = 0;
            if (fieldValues != null)
            {
                taggedCount = TagRecentTUsWithFieldValues(project, targetLang, updateStartTime, fieldValues);
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    task = result,
                    fieldValues = fieldValues != null ? (object)new
                    {
                        applied = true,
                        taggedTuCount = taggedCount
                    } : null
                }
            };
        }

        /// <summary>
        /// 为 TM 中最近修改的 TU 添加字段值。
        /// 仅标记 updateStartTime 之后修改的 TU（即本次回写新增/更新的条目），
        /// 不影响 TM 中已有的历史条目。
        /// </summary>
        private static int TagRecentTUsWithFieldValues(
            FileBasedProject project,
            string targetLang,
            DateTime updateStartTime,
            Dictionary<string, string> fieldValues)
        {
            // 从项目配置获取可更新的 TM 文件路径
            var config = project.GetTranslationProviderConfiguration();
            var tmPaths = new List<string>();

            foreach (var entry in config.Entries)
            {
                if (!entry.PerformUpdate) continue;
                try
                {
                    var uri = entry.MainTranslationProvider.Uri;
                    var path = Uri.UnescapeDataString(uri.AbsolutePath);
                    // Windows 路径: /C:/path → C:/path
                    if (path.Length > 2 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
                        path = path.Substring(1);
                    if (File.Exists(path))
                        tmPaths.Add(path);
                }
                catch { /* 非文件型 TM，跳过 */ }
            }

            if (tmPaths.Count == 0) return 0;

            var info = project.GetProjectInfo();
            int totalTagged = 0;

            foreach (var tmPath in tmPaths)
            {
                var tm = new FileBasedTranslationMemory(tmPath);

                // 确保 TM 中有对应的字段定义
                foreach (var kv in fieldValues)
                {
                    var fd = tm.FieldDefinitions.FirstOrDefault(
                        f => f.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (fd == null)
                    {
                        fd = new FieldDefinition(kv.Key, FieldValueType.SinglePicklist);
                        fd.PicklistItems.Add(kv.Value);
                        tm.FieldDefinitions.Add(fd);
                    }
                    else if ((fd.ValueType == FieldValueType.SinglePicklist
                              || fd.ValueType == FieldValueType.MultiplePicklist)
                             && !fd.PicklistItems.Any(
                                 pi => pi.Name.Equals(kv.Value, StringComparison.OrdinalIgnoreCase)))
                    {
                        fd.PicklistItems.Add(kv.Value);
                    }
                }
                tm.Save();

                // 确定要处理的目标语言
                var targetLanguages = new List<Language>();
                if (!string.IsNullOrEmpty(targetLang))
                {
                    targetLanguages.Add(MakeLanguage(targetLang));
                }
                else
                {
                    targetLanguages.AddRange(info.TargetLanguages);
                }

                foreach (var tgtLang in targetLanguages)
                {
                    try
                    {
                        var langPair = new LanguagePair(
                            info.SourceLanguage.CultureInfo,
                            tgtLang.CultureInfo);
                        var langDir = tm.GetLanguageDirection(langPair);
                        var iterator = new RegularIterator(100);

                        TranslationUnit[] tus;
                        while ((tus = langDir.GetTranslationUnits(ref iterator)) != null && tus.Length > 0)
                        {
                            foreach (var tu in tus)
                            {
                                if (tu.SystemFields.ChangeDate >= updateStartTime)
                                {
                                    foreach (var kv in fieldValues)
                                    {
                                        // 移除已有的同名字段值（避免重复）
                                        var existing = tu.FieldValues
                                            .FirstOrDefault(f => f.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                                        if (existing != null)
                                            tu.FieldValues.Remove(existing);

                                        // 添加新字段值
                                        tu.FieldValues.Add(
                                            new SinglePicklistFieldValue(kv.Key, new PicklistItem(kv.Value)));
                                    }
                                    langDir.UpdateTranslationUnit(tu);
                                    totalTagged++;
                                }
                            }
                        }
                    }
                    catch
                    {
                        // 该 TM 可能不包含此语言方向，跳过
                    }
                }

                tm.Save();
            }

            return totalTagged;
        }

        /// <summary>
        /// 获取项目分析统计。
        /// params: project_path
        /// </summary>
        public static CommandResponse GetProjectStats(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var project = GetProject(projectPath);
            var stats = GetStatsData(project);

            return new CommandResponse { Success = true, Data = stats };
        }

        private static object GetStatsData(FileBasedProject project)
        {
            try
            {
                var projectStats = project.GetProjectStatistics();
                var results = new List<object>();

                if (projectStats.TargetLanguageStatistics != null)
                {
                    foreach (var targetStat in projectStats.TargetLanguageStatistics)
                    {
                        var analysis = targetStat.AnalysisStatistics;
                        if (analysis == null) continue;

                        var fuzzyBands = new List<object>();
                        if (analysis.Fuzzy != null)
                        {
                            foreach (var band in analysis.Fuzzy)
                            {
                                fuzzyBands.Add(new
                                {
                                    min = band.Band.MinimumMatchValue,
                                    max = band.Band.MaximumMatchValue,
                                    segments = band.Segments,
                                    words = band.Words
                                });
                            }
                        }

                        results.Add(new
                        {
                            targetLanguage = targetStat.TargetLanguage.CultureInfo.Name,
                            perfect = new { segments = analysis.Perfect?.Segments ?? 0, words = analysis.Perfect?.Words ?? 0 },
                            exact = new { segments = analysis.Exact?.Segments ?? 0, words = analysis.Exact?.Words ?? 0 },
                            inContextExact = new { segments = analysis.InContextExact?.Segments ?? 0, words = analysis.InContextExact?.Words ?? 0 },
                            repetitions = new { segments = analysis.Repetitions?.Segments ?? 0, words = analysis.Repetitions?.Words ?? 0 },
                            neww = new { segments = analysis.New?.Segments ?? 0, words = analysis.New?.Words ?? 0 },
                            total = new { segments = analysis.Total?.Segments ?? 0, words = analysis.Total?.Words ?? 0 },
                            fuzzy = fuzzyBands
                        });
                    }
                }

                return results;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 列出项目中的文件。
        /// params: project_path, target_language?
        /// </summary>
        public static CommandResponse ListProjectFiles(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");

            var project = GetProject(projectPath);
            var info = project.GetProjectInfo();

            // 源文件
            var sourceFiles = project.GetSourceLanguageFiles();
            var sourceList = sourceFiles.Select(f => new
            {
                id = f.Id.ToString(),
                name = f.Name,
                role = f.Role.ToString(),
                fileSize = f.Size
            }).ToArray();

            // 目标文件
            var targetList = new List<object>();
            var languages = !string.IsNullOrEmpty(targetLang)
                ? new[] { MakeLanguage(targetLang) }
                : info.TargetLanguages;

            foreach (var lang in languages)
            {
                var files = project.GetTargetLanguageFiles(lang);
                foreach (var f in files)
                {
                    targetList.Add(new
                    {
                        id = f.Id.ToString(),
                        name = f.Name,
                        language = lang.CultureInfo.Name,
                        role = f.Role.ToString()
                    });
                }
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    projectName = info.Name,
                    sourceLanguage = info.SourceLanguage.CultureInfo.Name,
                    targetLanguages = info.TargetLanguages.Select(l => l.CultureInfo.Name).ToArray(),
                    sourceFiles = sourceList,
                    targetFiles = targetList
                }
            };
        }

        // ─── TM 管理命令 ────────────────────────────────────────

        /// <summary>
        /// 创建新的文件型 TM。
        /// params: tm_path, source_language, target_language, description?
        /// </summary>
        public static CommandResponse CreateTm(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var sourceLang = RequireString(p, "source_language");
            var targetLang = RequireString(p, "target_language");
            var description = GetString(p, "description") ?? "";

            // 确保目录存在
            var dir = Path.GetDirectoryName(tmPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // 判断是否需要字符索引（CJK 语言）
            var cjkCodes = new[] { "zh", "ja", "ko" };
            var sourceIsCjk = cjkCodes.Any(c => sourceLang.StartsWith(c, StringComparison.OrdinalIgnoreCase));
            var targetIsCjk = cjkCodes.Any(c => targetLang.StartsWith(c, StringComparison.OrdinalIgnoreCase));

            var fuzzyIndexes = FuzzyIndexes.SourceWordBased | FuzzyIndexes.TargetWordBased;
            if (sourceIsCjk) fuzzyIndexes |= FuzzyIndexes.SourceCharacterBased;
            if (targetIsCjk) fuzzyIndexes |= FuzzyIndexes.TargetCharacterBased;

            var tm = new FileBasedTranslationMemory(
                tmPath,
                description,
                CultureInfo.GetCultureInfo(sourceLang),
                CultureInfo.GetCultureInfo(targetLang),
                fuzzyIndexes,
                BuiltinRecognizers.RecognizeAll,
                TokenizerFlags.DefaultFlags,
                WordCountFlags.DefaultFlags
            );
            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    sourceLang,
                    targetLang,
                    description
                }
            };
        }

        /// <summary>
        /// 导入 TMX 到 TM。
        /// params: tm_path, tmx_path
        /// </summary>
        public static CommandResponse ImportTmx(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var tmxPath = RequireString(p, "tmx_path");

            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");
            if (!File.Exists(tmxPath))
                throw new FileNotFoundException($"TMX 文件不存在: {tmxPath}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var importer = new TranslationMemoryImporter(tm.LanguageDirection);
            importer.ChunkSize = 50;
            importer.Import(tmxPath);

            var stats = importer.Statistics;

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    tmxPath,
                    added = stats.AddedTranslationUnits,
                    merged = stats.MergedTranslationUnits,
                    discarded = stats.DiscardedTranslationUnits,
                    errors = stats.Errors,
                    totalRead = stats.TotalRead
                }
            };
        }

        /// <summary>
        /// 从 TM 导出 TMX。
        /// params: tm_path, output_path
        /// </summary>
        public static CommandResponse ExportTmx(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var outputPath = RequireString(p, "output_path");

            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            // 确保输出目录存在
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tm = new FileBasedTranslationMemory(tmPath);
            var exporter = new TranslationMemoryExporter(tm.LanguageDirection);
            exporter.Export(outputPath, true);

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    outputPath,
                    exported = true
                }
            };
        }

        /// <summary>
        /// 搜索 TM。
        /// params: tm_path, text, mode? (normal/concordance), min_score?, max_results?
        /// </summary>
        public static CommandResponse SearchTm(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var text = RequireString(p, "text");
            var mode = GetString(p, "mode") ?? "normal";
            var minScore = GetInt(p, "min_score", 70);
            var maxResults = GetInt(p, "max_results", 10);

            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var langDir = tm.LanguageDirection;

            var settings = new SearchSettings
            {
                MinScore = minScore,
                MaxResults = maxResults,
                Mode = mode.ToLowerInvariant() == "concordance"
                    ? SearchMode.ConcordanceSearch
                    : SearchMode.NormalSearch
            };

            var results = langDir.SearchText(settings, text);
            var items = new List<object>();

            if (results != null)
            {
                foreach (var result in results)
                {
                    items.Add(new
                    {
                        score = result.ScoringResult?.Match ?? 0,
                        source = result.MemoryTranslationUnit?.SourceSegment?.ToPlain() ?? "",
                        target = result.MemoryTranslationUnit?.TargetSegment?.ToPlain() ?? ""
                    });
                }
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    query = text,
                    mode,
                    resultCount = items.Count,
                    results = items
                }
            };
        }
        // ─── 分析报告命令 ────────────────────────────────────────

        /// <summary>
        /// 导出完整的分析报告数据（含跨文件重复、字符数、百分比、每文件明细）。
        /// params: project_path
        /// </summary>
        public static CommandResponse ExportAnalysisReport(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var project = GetProject(projectPath);
            var info = project.GetProjectInfo();

            // 获取 TM 名称列表
            var tmNames = new List<string>();
            try
            {
                var config = project.GetTranslationProviderConfiguration();
                foreach (var entry in config.Entries)
                {
                    try
                    {
                        var uri = entry.MainTranslationProvider.Uri;
                        tmNames.Add(Path.GetFileName(uri.LocalPath));
                    }
                    catch { }
                }
            }
            catch { }

            // 获取统计
            var projectStats = project.GetProjectStatistics();
            var languages = new List<object>();

            if (projectStats.TargetLanguageStatistics != null)
            {
                foreach (var targetStat in projectStats.TargetLanguageStatistics)
                {
                    var analysis = targetStat.AnalysisStatistics;
                    if (analysis == null) continue;

                    var lang = targetStat.TargetLanguage.CultureInfo;
                    var totalWords = analysis.Total?.Words ?? 1;

                    // 总计统计（10个类别按固定顺序）
                    var categories = BuildCategoryList(analysis, totalWords);
                    var totalStat = MakeStat(analysis.Total, totalWords);

                    // 计算 Chars/Word 比例
                    var totalChars = 0;
                    try { totalChars = analysis.Total?.Characters ?? 0; } catch { }
                    var charsPerWord = totalWords > 0 && totalChars > 0
                        ? Math.Round((double)totalChars / totalWords, 2)
                        : 0.0;

                    // 每文件明细
                    var fileDetails = new List<object>();
                    try
                    {
                        var targetFiles = project.GetTargetLanguageFiles(targetStat.TargetLanguage);
                        foreach (var file in targetFiles)
                        {
                            if (file.Role != FileRole.Translatable) continue;
                            var fileAnalysis = file.AnalysisStatistics;
                            if (fileAnalysis == null) continue;

                            var fileTotalWords = fileAnalysis.Total?.Words ?? 1;
                            var fileChars = 0;
                            try { fileChars = fileAnalysis.Total?.Characters ?? 0; } catch { }

                            fileDetails.Add(new
                            {
                                name = file.Name,
                                categories = BuildCategoryList(fileAnalysis, fileTotalWords),
                                total = MakeStat(fileAnalysis.Total, fileTotalWords),
                                charsPerWord = fileTotalWords > 0 && fileChars > 0
                                    ? Math.Round((double)fileChars / fileTotalWords, 2)
                                    : 0.0
                            });
                        }
                    }
                    catch { }

                    // 文件数量
                    var fileCount = 0;
                    try { fileCount = project.GetTargetLanguageFiles(targetStat.TargetLanguage).Count(f => f.Role == FileRole.Translatable); }
                    catch { }

                    languages.Add(new
                    {
                        targetLanguage = lang.Name,
                        displayName = lang.DisplayName,
                        fileCount,
                        totals = new
                        {
                            categories,
                            total = totalStat,
                            charsPerWord
                        },
                        files = fileDetails
                    });
                }
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    projectName = info.Name,
                    sourceLanguage = info.SourceLanguage.CultureInfo.Name,
                    localProjectFolder = info.LocalProjectFolder,
                    createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    task = "Analyze Files",
                    translationProviders = tmNames,
                    languages
                }
            };
        }

        /// <summary>将 SDK 统计项转为标准 JSON 对象（通过反射安全访问属性）</summary>
        private static object MakeStat(object stat, int totalWords)
        {
            if (stat == null)
                return new { segments = 0, words = 0, characters = 0, percent = 0.0, placeables = 0 };

            int segments = 0, words = 0, characters = 0, placeables = 0;
            var type = stat.GetType();
            try { var p = type.GetProperty("Segments"); if (p != null) segments = Convert.ToInt32(p.GetValue(stat)); } catch { }
            try { var p = type.GetProperty("Words"); if (p != null) words = Convert.ToInt32(p.GetValue(stat)); } catch { }
            try { var p = type.GetProperty("Characters"); if (p != null) characters = Convert.ToInt32(p.GetValue(stat)); } catch { }
            try { var p = type.GetProperty("Placeables"); if (p != null) placeables = Convert.ToInt32(p.GetValue(stat)); } catch { }

            double percent = totalWords > 0 ? Math.Round((double)words / totalWords, 4) : 0.0;

            return new { segments, words, characters, percent, placeables };
        }

        /// <summary>按固定顺序构建10个匹配类别列表</summary>
        private static List<object> BuildCategoryList(AnalysisStatistics analysis, int totalWords)
        {
            var categories = new List<object>();

            // 1. PerfectMatch
            categories.Add(new { type = "PerfectMatch", stat = MakeStat(analysis.Perfect, totalWords) });
            // 2. Context Match
            categories.Add(new { type = "Context Match", stat = MakeStat(analysis.InContextExact, totalWords) });
            // 3. Repetitions
            categories.Add(new { type = "Repetitions", stat = MakeStat(analysis.Repetitions, totalWords) });
            // 4. Cross-file Repetitions (属性名因 SDK 版本而异，通过反射尝试访问)
            object crossFileReps = null;
            try
            {
                var crProp = typeof(AnalysisStatistics).GetProperty("CrossFileRepetitions")
                          ?? typeof(AnalysisStatistics).GetProperty("CrossRep");
                if (crProp != null) crossFileReps = crProp.GetValue(analysis);
            }
            catch { }
            categories.Add(new { type = "Cross-file Repetitions", stat = MakeStat(crossFileReps, totalWords) });
            // 5. 100% (Exact)
            categories.Add(new { type = "100%", stat = MakeStat(analysis.Exact, totalWords) });

            // 6-9. Fuzzy bands
            var fuzzyLabels = new[] {
                new { label = "95% - 99%", min = 95, max = 99 },
                new { label = "85% - 94%", min = 85, max = 94 },
                new { label = "75% - 84%", min = 75, max = 84 },
                new { label = "50% - 74%", min = 50, max = 74 }
            };

            foreach (var fl in fuzzyLabels)
            {
                object bandStat = null;
                if (analysis.Fuzzy != null)
                {
                    foreach (var band in analysis.Fuzzy)
                    {
                        if (band.Band.MinimumMatchValue == fl.min && band.Band.MaximumMatchValue == fl.max)
                        {
                            bandStat = band;
                            break;
                        }
                    }
                }
                categories.Add(new { type = fl.label, stat = MakeStat(bandStat, totalWords) });
            }

            // 10. New/AT
            categories.Add(new { type = "New/AT", stat = MakeStat(analysis.New, totalWords) });

            return categories;
        }

        // ─── TM 管理命令 ────────────────────────────────────────

        /// <summary>
        /// 向 TM 添加自定义字段并设置值。
        /// params: tm_path, field_name, field_type (Text/SinglePicklist/MultiplePicklist/Integer/DateTime),
        ///         values (string array, 仅 Picklist 类型需要)
        /// </summary>
        public static CommandResponse AddTmField(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var fieldName = RequireString(p, "field_name");
            var fieldType = GetString(p, "field_type") ?? "SinglePicklist";
            var values = GetStringArray(p, "values");

            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            var tm = new FileBasedTranslationMemory(tmPath);

            // 解析字段类型
            FieldValueType fvType;
            switch (fieldType.ToLowerInvariant())
            {
                case "text":
                case "singlestring":
                    fvType = FieldValueType.SingleString;
                    break;
                case "list":
                case "singlepicklist":
                    fvType = FieldValueType.SinglePicklist;
                    break;
                case "multilist":
                case "multiplepicklist":
                    fvType = FieldValueType.MultiplePicklist;
                    break;
                case "integer":
                case "int":
                    fvType = FieldValueType.Integer;
                    break;
                case "datetime":
                case "date":
                    fvType = FieldValueType.DateTime;
                    break;
                case "multiplestring":
                case "multitext":
                    fvType = FieldValueType.MultipleString;
                    break;
                default:
                    throw new ArgumentException($"不支持的字段类型: {fieldType}。可选: Text, List, MultiList, Integer, DateTime, MultiText");
            }

            // 检查字段是否已存在
            var existing = tm.FieldDefinitions.FirstOrDefault(
                f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                // 字段已存在，仅追加 Picklist 值
                if ((fvType == FieldValueType.SinglePicklist || fvType == FieldValueType.MultiplePicklist)
                    && values.Length > 0)
                {
                    foreach (var v in values)
                    {
                        if (!existing.PicklistItems.Any(
                            pi => pi.Name.Equals(v, StringComparison.OrdinalIgnoreCase)))
                        {
                            existing.PicklistItems.Add(v);
                        }
                    }
                    tm.Save();
                }

                return new CommandResponse
                {
                    Success = true,
                    Data = new
                    {
                        tmPath,
                        fieldName = existing.Name,
                        fieldType = existing.ValueType.ToString(),
                        picklistValues = existing.PicklistItems.Select(pi => pi.Name).ToArray(),
                        action = "updated"
                    }
                };
            }

            // 新建字段
            var fieldDef = new FieldDefinition(fieldName, fvType);

            // 如果是 Picklist 类型，添加值
            if ((fvType == FieldValueType.SinglePicklist || fvType == FieldValueType.MultiplePicklist)
                && values.Length > 0)
            {
                foreach (var v in values)
                {
                    fieldDef.PicklistItems.Add(v);
                }
            }

            tm.FieldDefinitions.Add(fieldDef);
            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    fieldName = fieldDef.Name,
                    fieldType = fieldDef.ValueType.ToString(),
                    picklistValues = fieldDef.PicklistItems.Select(pi => pi.Name).ToArray(),
                    action = "created"
                }
            };
        }

        // ─── Group A: 文件/TM 移除 + PerfectMatch + 报告导出 ───────────

        /// <summary>
        /// 从项目中移除源文件（按文件 ID 或名称）。
        /// params: project_path, file_ids[]? (GUID 字符串), file_names[]? (文件名)
        /// 至少需要提供 file_ids 或 file_names 其中之一。
        /// </summary>
        public static CommandResponse RemoveFile(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var fileIds = GetStringArray(p, "file_ids");
            var fileNames = GetStringArray(p, "file_names");

            if (fileIds.Length == 0 && fileNames.Length == 0)
                throw new ArgumentException("至少需要提供 file_ids 或 file_names 其中之一");

            var project = GetProject(projectPath);
            var sourceFiles = project.GetSourceLanguageFiles();

            var idsToRemove = new List<Guid>();

            // 按 GUID 匹配
            foreach (var idStr in fileIds)
            {
                if (Guid.TryParse(idStr, out var g))
                {
                    if (sourceFiles.Any(f => f.Id == g))
                        idsToRemove.Add(g);
                }
            }

            // 按名称匹配
            foreach (var name in fileNames)
            {
                var match = sourceFiles.FirstOrDefault(
                    f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match != null && !idsToRemove.Contains(match.Id))
                    idsToRemove.Add(match.Id);
            }

            if (idsToRemove.Count == 0)
                throw new InvalidOperationException("没有匹配到要移除的文件");

            // FileBasedProject 没有 RemoveFiles(Guid[])，使用 DeleteFilesAndDependencies(string id)
            foreach (var id in idsToRemove)
            {
                project.DeleteFilesAndDependencies(id.ToString());
            }
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    removedCount = idsToRemove.Count,
                    removedIds = idsToRemove.Select(g => g.ToString()).ToArray()
                }
            };
        }

        /// <summary>
        /// 从项目中移除 TM（按 TM 文件路径匹配）。
        /// params: project_path, tm_path
        /// </summary>
        public static CommandResponse RemoveTm(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var tmPath = RequireString(p, "tm_path");

            var project = GetProject(projectPath);
            var config = project.GetTranslationProviderConfiguration();

            var targetFullPath = Path.GetFullPath(tmPath).Replace('\\', '/');
            var removed = new List<string>();

            for (int i = config.Entries.Count - 1; i >= 0; i--)
            {
                var entry = config.Entries[i];
                try
                {
                    var uri = entry.MainTranslationProvider.Uri;
                    var entryPath = Uri.UnescapeDataString(uri.AbsolutePath);
                    if (entryPath.Length > 2 && entryPath[0] == '/'
                        && char.IsLetter(entryPath[1]) && entryPath[2] == ':')
                        entryPath = entryPath.Substring(1);
                    entryPath = Path.GetFullPath(entryPath).Replace('\\', '/');

                    if (entryPath.Equals(targetFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        removed.Add(entryPath);
                        config.Entries.RemoveAt(i);
                    }
                }
                catch { /* 非文件型 TM，跳过 */ }
            }

            if (removed.Count == 0)
                throw new InvalidOperationException($"项目中未找到 TM: {tmPath}");

            project.UpdateTranslationProviderConfiguration(config);
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    removedCount = removed.Count,
                    remainingTMs = config.Entries.Count
                }
            };
        }

        /// <summary>
        /// 应用 PerfectMatch 任务（需项目已挂载 Previous Translation 参考文件）。
        /// params: project_path, target_language?
        /// </summary>
        public static CommandResponse ApplyPerfectMatch(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);

            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            var result = RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.PerfectMatch);
            project.Save();

            return new CommandResponse { Success = true, Data = result };
        }

        /// <summary>
        /// 导出任务报告（Word Count / Translation Count / Analyze / QA 等）。
        /// 先运行对应任务（如 run_task=true），再将所有生成的报告保存到 output_folder。
        /// params: project_path, report_type (word_count / translation_count / analyze / qa / perfectmatch),
        ///         output_folder, format? (Xml / Html / Excel, 默认 Xml), target_language?, run_task? (默认 true)
        /// </summary>
        public static CommandResponse ExportReport(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var reportType = RequireString(p, "report_type").ToLowerInvariant();
            var outputFolder = RequireString(p, "output_folder");
            var format = (GetString(p, "format") ?? "Xml");
            var targetLang = GetString(p, "target_language");
            var runTask = GetBool(p, "run_task", true);

            // 映射 report_type 到 task template id
            string taskId;
            switch (reportType)
            {
                case "word_count":
                case "wordcount":
                    taskId = AutomaticTaskTemplateIds.WordCount;
                    break;
                case "translation_count":
                case "translationcount":
                    taskId = "Sdl.ProjectAutomation.AutomaticTasks.TranslationCount";
                    break;
                case "analyze":
                case "analyze_files":
                    taskId = AutomaticTaskTemplateIds.AnalyzeFiles;
                    break;
                case "qa":
                case "verify":
                case "verify_files":
                    taskId = AutomaticTaskTemplateIds.VerifyFiles;
                    break;
                case "perfectmatch":
                case "perfect_match":
                    taskId = AutomaticTaskTemplateIds.PerfectMatch;
                    break;
                default:
                    throw new ArgumentException(
                        $"不支持的 report_type: {reportType}。可选: word_count, translation_count, analyze, qa, perfectmatch");
            }

            Directory.CreateDirectory(outputFolder);

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);
            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            object taskResult = null;
            if (runTask)
            {
                taskResult = RunAutoTask(project, fileIds, taskId);
                project.Save();
            }

            // 查找对应任务的报告。项目报告通过 Reports 目录持久化，同时可通过 API 获取。
            // 使用反射安全访问 project.GetTaskReports() 或等价方法。
            var exportedReports = new List<object>();

            try
            {
                // FileBasedProject.GetTaskReports() 返回 ProjectAutomation.Core.ITaskReport[]
                var method = project.GetType().GetMethod("GetTaskReports", Type.EmptyTypes);
                if (method != null)
                {
                    var reports = method.Invoke(project, null) as System.Collections.IEnumerable;
                    if (reports != null)
                    {
                        foreach (var report in reports)
                        {
                            try
                            {
                                var reportType2 = report.GetType();
                                var idProp = reportType2.GetProperty("Id");
                                var nameProp = reportType2.GetProperty("Name");
                                var templateIdProp = reportType2.GetProperty("TaskTemplateId");

                                var reportId = idProp?.GetValue(report);
                                var reportName = nameProp?.GetValue(report)?.ToString() ?? "report";
                                var templateId = templateIdProp?.GetValue(report)?.ToString() ?? "";

                                // 仅导出匹配当前 taskId 的报告
                                if (!string.IsNullOrEmpty(templateId) &&
                                    !templateId.Equals(taskId, StringComparison.OrdinalIgnoreCase))
                                    continue;

                                // 文件名清洗
                                var safeName = string.Join("_",
                                    reportName.Split(Path.GetInvalidFileNameChars()));
                                var ext = format.Equals("Excel", StringComparison.OrdinalIgnoreCase) ? ".xlsx"
                                        : format.Equals("Html", StringComparison.OrdinalIgnoreCase) ? ".html"
                                        : ".xml";
                                var outPath = Path.Combine(outputFolder, safeName + ext);

                                // 调用 project.SaveTaskReportAs(reportId, outPath, ReportFormat)
                                var saveMethod = project.GetType().GetMethod("SaveTaskReportAs");
                                if (saveMethod != null && reportId != null)
                                {
                                    var reportFormatType = saveMethod.GetParameters()[2].ParameterType;
                                    var formatEnum = Enum.Parse(reportFormatType, format, true);
                                    saveMethod.Invoke(project, new object[] { reportId, outPath, formatEnum });

                                    exportedReports.Add(new
                                    {
                                        name = reportName,
                                        taskTemplateId = templateId,
                                        path = outPath
                                    });
                                }
                            }
                            catch (Exception exReport)
                            {
                                exportedReports.Add(new
                                {
                                    error = exReport.Message,
                                    inner = exReport.InnerException?.Message
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 报告 API 失败，返回错误但保留任务结果
                return new CommandResponse
                {
                    Success = false,
                    Error = $"报告导出失败: {ex.Message}",
                    Data = new { task = taskResult, exportedReports }
                };
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    reportType,
                    taskId,
                    format,
                    outputFolder,
                    task = taskResult,
                    exportedCount = exportedReports.Count,
                    reports = exportedReports
                }
            };
        }

        // ─── Group B: PerfectMatch 参考双语文件挂载 ─────────────────

        /// <summary>
        /// 运行 PerfectMatch 任务，挂载参考双语文件（Previous Translation Provider）。
        /// params: project_path, reference_files[] (已翻译的 SDLXLIFF 路径数组),
        ///         target_language? (挂载到指定目标语言；默认应用到所有目标语言)
        /// </summary>
        public static CommandResponse PreTranslateWithPerfectMatch(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var refFiles = GetStringArray(p, "reference_files");
            var targetLang = GetString(p, "target_language");

            if (refFiles.Length == 0)
                throw new ArgumentException("reference_files 不能为空");

            var existingRefs = refFiles.Where(File.Exists).ToArray();
            if (existingRefs.Length == 0)
                throw new FileNotFoundException("所有 reference_files 都不存在");

            var project = GetProject(projectPath);
            var info = project.GetProjectInfo();

            // 将参考双语文件挂载为 Previous Translation Providers（按目标语言分别挂载）
            var targetLanguages = !string.IsNullOrEmpty(targetLang)
                ? new[] { MakeLanguage(targetLang) }
                : info.TargetLanguages;

            var mountedPerLang = new List<object>();

            foreach (var lang in targetLanguages)
            {
                try
                {
                    // 通过反射调用 project.UpdatePreviousTranslationDocumentsSettings / AddPreviousTranslationProvider
                    // 不同版本 API 不同，使用 ProjectSettings 方式统一
                    var settings = project.GetSettings(lang);

                    // 尝试用 PreviousTranslationProvider 配置（反射查找相应类型）
                    var previousTransType = FindType("Sdl.ProjectAutomation.Settings.PreviousTranslationProviderConfiguration");
                    if (previousTransType == null)
                        previousTransType = FindType("Sdl.ProjectAutomation.Core.PreviousTranslationProviderConfiguration");

                    if (previousTransType != null)
                    {
                        var getGroup = typeof(ISettingsBundle).GetMethod(
                            "GetSettingsGroup", new[] { typeof(string) });
                        // 直接用泛型 API
                        var method = settings.GetType().GetMethod("GetSettingsGroup",
                            Type.EmptyTypes);
                        // 备选：挂载到 PerfectMatchTaskSettings
                    }

                    // 备用方案：直接将参考文件添加到 project 的 Previous Translation Documents
                    // 通过 FileBasedProject.AddPreviousTranslationDocuments(Language, paths)
                    var addMethod = project.GetType().GetMethod(
                        "AddPreviousTranslationDocuments",
                        new[] { typeof(Language), typeof(string[]) });
                    if (addMethod != null)
                    {
                        addMethod.Invoke(project, new object[] { lang, existingRefs });
                        mountedPerLang.Add(new
                        {
                            language = lang.CultureInfo.Name,
                            files = existingRefs,
                            method = "AddPreviousTranslationDocuments"
                        });
                    }
                    else
                    {
                        // 回退：直接写 PerfectMatchTaskSettings.PreviousDocumentsPaths
                        var pmSettingsType = FindType("Sdl.ProjectAutomation.Settings.PerfectMatchTaskSettings");
                        if (pmSettingsType != null)
                        {
                            var genMethod = settings.GetType().GetMethod("GetSettingsGroup",
                                Type.EmptyTypes)?.MakeGenericMethod(pmSettingsType);
                            if (genMethod != null)
                            {
                                var pmSettings = genMethod.Invoke(settings, null);
                                var pathsProp = pmSettingsType.GetProperty("PreviousDocumentsPaths");
                                pathsProp?.SetValue(pmSettings, existingRefs);
                                project.UpdateSettings(lang, settings);
                            }
                        }
                        mountedPerLang.Add(new
                        {
                            language = lang.CultureInfo.Name,
                            files = existingRefs,
                            method = "PerfectMatchTaskSettings"
                        });
                    }
                }
                catch (Exception exLang)
                {
                    mountedPerLang.Add(new
                    {
                        language = lang.CultureInfo.Name,
                        error = exLang.Message
                    });
                }
            }

            project.Save();

            // 运行 PerfectMatch 任务
            var fileIds = GetTargetFileIds(project, targetLang);
            var taskResult = fileIds.Length > 0
                ? RunAutoTask(project, fileIds, AutomaticTaskTemplateIds.PerfectMatch)
                : null;
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    mountedPerLanguage = mountedPerLang,
                    task = taskResult
                }
            };
        }

        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(fullName);
                    if (t != null) return t;
                }
                catch { }
            }

            // 程序集可能还未加载。尝试根据命名空间从 MultiTerm 安装目录直接 LoadFrom。
            string[] candidates = null;
            if (fullName.StartsWith("Sdl.MultiTerm.Client.Api"))
                candidates = new[] { "Sdl.MultiTerm.Client.Api.dll" };
            else if (fullName.StartsWith("Sdl.MultiTerm.Convert.Api"))
                candidates = new[] { "Sdl.MultiTerm.Convert.Api.dll" };
            else if (fullName.StartsWith("Sdl.MultiTerm."))
                candidates = new[] {
                    "Sdl.MultiTerm.Client.Api.dll",
                    "Sdl.MultiTerm.Convert.Api.dll",
                    "Sdl.MultiTerm.Core.Contracts.dll",
                    "Sdl.MultiTerm.Client.TermAccess.dll",
                };

            if (candidates != null)
            {
                foreach (var dll in candidates)
                {
                    var path = Path.Combine(Program.MultiTermPath, dll);
                    if (!File.Exists(path)) continue;
                    try
                    {
                        var asm = Assembly.LoadFrom(path);
                        var t = asm.GetType(fullName);
                        if (t != null) return t;
                    }
                    catch { }
                }
            }
            return null;
        }

        // ─── Group C: Termbase 操作（MultiTerm SDK） ─────────────────

        /// <summary>
        /// 创建新的 MultiTerm 术语库。
        /// 依赖 MultiTerm SDK。支持语言列表。
        /// params: termbase_path (.sdltb), name, languages[] (如 ["en-US", "ru-RU"]), description?
        /// </summary>
        public static CommandResponse CreateTermbase(JsonElement p)
        {
            var tbPath = RequireString(p, "termbase_path");
            var name = RequireString(p, "name");
            var languages = GetStringArray(p, "languages");
            var description = GetString(p, "description") ?? "";

            if (languages.Length < 2)
                throw new ArgumentException("至少需要两个语言 (languages)");

            var dir = Path.GetDirectoryName(tbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // 通过反射调用 MultiTerm SDK 的 Termbase.Create
            // Sdl.MultiTerm.Client.Api.LocalTermbase 或 Sdl.MultiTerm.Convert.Api.Termbase
            var tbType = FindType("Sdl.MultiTerm.Client.Api.LocalTermbase")
                ?? FindType("Sdl.MultiTerm.Convert.Api.Termbase")
                ?? FindType("Sdl.MultiTerm.Core.Entities.Termbase");

            if (tbType == null)
                throw new InvalidOperationException(
                    "未找到 MultiTerm SDK 术语库类型。请确认已安装 MultiTerm 18。");

            // 简化策略：构造最小 XDT 定义，然后用 Convert API 创建空 termbase
            // MultiTerm SDK API 差异大，使用命令行 MultiTerm.exe /createtb 是最稳妥方式
            // 这里留调用接口，实际采用模板法：用户提供 xdt 模板，运行时实例化
            var xdtDefinition = GetString(p, "definition_path");

            if (string.IsNullOrEmpty(xdtDefinition))
            {
                // 生成最小 XDT
                xdtDefinition = GenerateMinimalXdt(tbPath + ".xdt", name, description, languages);
            }

            // 调用 MultiTerm 命令行创建 termbase（最可靠）
            // 或者直接复制一个空 termbase 模板
            var mtExe = Path.Combine(Program.MultiTermPath, "MultiTerm.exe");
            if (!File.Exists(mtExe))
                throw new FileNotFoundException($"未找到 MultiTerm.exe: {mtExe}");

            // MultiTerm 无 CLI 直接创建 termbase，使用 Convert API + TermbaseFactory
            var tbFactoryType = FindType("Sdl.MultiTerm.Convert.Api.TermbaseFactory")
                ?? FindType("Sdl.MultiTerm.Client.Api.TermbaseFactory");

            string creationMethod = "unknown";
            if (tbFactoryType != null)
            {
                try
                {
                    var createMethod = tbFactoryType.GetMethod("CreateTermbase",
                        new[] { typeof(string), typeof(string) });
                    createMethod?.Invoke(null, new object[] { tbPath, xdtDefinition });
                    creationMethod = "TermbaseFactory.CreateTermbase";
                }
                catch (Exception exCreate)
                {
                    throw new InvalidOperationException(
                        $"MultiTerm CreateTermbase 失败: {exCreate.Message}");
                }
            }
            else
            {
                throw new InvalidOperationException(
                    "未找到 TermbaseFactory。需要手动通过 MultiTerm Desktop 创建 termbase，或使用 definition_path 指定现有 xdt 模板。");
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    termbasePath = tbPath,
                    name,
                    languages,
                    description,
                    xdtDefinition,
                    creationMethod
                }
            };
        }

        /// <summary>
        /// 生成最小的 XDT（Termbase Definition）文件。
        /// </summary>
        private static string GenerateMinimalXdt(
            string xdtPath, string name, string description, string[] languages)
        {
            var languagesXml = string.Join("\n", languages.Select(code =>
            {
                var ci = CultureInfo.GetCultureInfo(code);
                return $"      <languageGrp lang=\"{ci.Name}\" name=\"{ci.EnglishName}\"/>";
            }));

            var xml = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<termbase>
  <mtfXML>
    <header>
      <fileDesc>
        <titleStmt>
          <title>{System.Security.SecurityElement.Escape(name)}</title>
        </titleStmt>
        <publicationStmt>
          <p>{System.Security.SecurityElement.Escape(description)}</p>
        </publicationStmt>
      </fileDesc>
      <encodingDesc>
        <p type=""XCSURI""/>
      </encodingDesc>
      <languages>
{languagesXml}
      </languages>
    </header>
  </mtfXML>
</termbase>";
            File.WriteAllText(xdtPath, xml, new System.Text.UTF8Encoding(false));
            return xdtPath;
        }

        /// <summary>
        /// 向项目添加 termbase。
        /// params: project_path, termbase_path (.sdltb)
        /// </summary>
        public static CommandResponse AddTermbase(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var tbPath = RequireString(p, "termbase_path");

            if (!File.Exists(tbPath))
                throw new FileNotFoundException($"Termbase 不存在: {tbPath}");

            var project = GetProject(projectPath);

            // 获取 termbase config（通过反射，API 在 Sdl.ProjectAutomation.Settings.TermbaseConfiguration）
            var tbConfigType = FindType("Sdl.ProjectAutomation.Settings.TermbaseConfiguration");

            // 实际 API：GetTermbaseConfiguration(bool) / UpdateTermbaseConfiguration(TermbaseConfiguration)
            var getMethod = project.GetType().GetMethods()
                .FirstOrDefault(m => m.Name == "GetTermbaseConfiguration" && m.GetParameters().Length == 1);
            var updateMethod = project.GetType().GetMethods()
                .FirstOrDefault(m => m.Name == "UpdateTermbaseConfiguration" && m.GetParameters().Length == 1);

            if (getMethod == null || updateMethod == null)
                throw new InvalidOperationException("项目不支持 termbase 配置 API");

            // bool 参数：是否解析远端 termbase（这里用 true 拿到完整配置）
            var config = getMethod.Invoke(project, new object[] { true });
            var configType = config.GetType();

            // LocalTermbase 引用（Sdl.ProjectAutomation.Settings.LocalTermbase 或类似）
            var localTbType = FindType("Sdl.ProjectAutomation.Settings.LocalTermbase")
                ?? FindType("Sdl.ProjectAutomation.Core.LocalTermbase")
                ?? FindType("Sdl.ProjectAutomation.Settings.TermbaseReference");

            if (localTbType == null)
                throw new InvalidOperationException("未找到 LocalTermbase / TermbaseReference 类型");

            object tbRef;
            var ctorWithPath = localTbType.GetConstructor(new[] { typeof(string) });
            if (ctorWithPath != null)
            {
                tbRef = ctorWithPath.Invoke(new object[] { tbPath });
            }
            else
            {
                tbRef = Activator.CreateInstance(localTbType);
                var pathProp = localTbType.GetProperty("FilePath")
                    ?? localTbType.GetProperty("Path");
                pathProp?.SetValue(tbRef, tbPath);
            }

            // Termbases 集合
            var termbasesProp = configType.GetProperty("Termbases");
            var termbasesCollection = termbasesProp?.GetValue(config);
            var addMethod = termbasesCollection?.GetType().GetMethod("Add", new[] { localTbType });
            addMethod?.Invoke(termbasesCollection, new[] { tbRef });

            updateMethod.Invoke(project, new[] { config });
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    termbasePath = tbPath,
                    projectPath
                }
            };
        }

        /// <summary>
        /// 查询 termbase。
        /// params: termbase_path, text, source_lang, target_lang, max_results?
        /// </summary>
        public static CommandResponse SearchTermbase(JsonElement p)
        {
            var tbPath = RequireString(p, "termbase_path");
            var text = RequireString(p, "text");
            var sourceLang = RequireString(p, "source_lang");
            var targetLang = RequireString(p, "target_lang");
            var maxResults = GetInt(p, "max_results", 20);

            if (!File.Exists(tbPath))
                throw new FileNotFoundException($"Termbase 不存在: {tbPath}");

            // MultiTerm Client API 加载 termbase 并查询
            var localTbType = FindType("Sdl.MultiTerm.Client.Api.LocalTermbase")
                ?? FindType("Sdl.MultiTerm.Client.Api.Termbase");
            if (localTbType == null)
                throw new InvalidOperationException("未找到 MultiTerm Termbase API 类型");

            object tb;
            var ctor = localTbType.GetConstructor(new[] { typeof(string) });
            if (ctor != null)
                tb = ctor.Invoke(new object[] { tbPath });
            else
                throw new InvalidOperationException("Termbase 类型构造器不匹配");

            // Search API：TermbaseSearch / Search(query, sourceLang, targetLang)
            var searchMethod = localTbType.GetMethod("Search",
                new[] { typeof(string), typeof(string), typeof(string), typeof(int) });
            if (searchMethod == null)
                searchMethod = localTbType.GetMethods()
                    .FirstOrDefault(m => m.Name == "Search" && m.GetParameters().Length >= 3);

            var results = new List<object>();

            if (searchMethod != null)
            {
                try
                {
                    var searchResult = searchMethod.Invoke(tb,
                        searchMethod.GetParameters().Length == 4
                            ? new object[] { text, sourceLang, targetLang, maxResults }
                            : new object[] { text, sourceLang, targetLang });

                    if (searchResult is System.Collections.IEnumerable enumerable)
                    {
                        int count = 0;
                        foreach (var item in enumerable)
                        {
                            if (count >= maxResults) break;
                            results.Add(SerializeTermEntry(item, sourceLang, targetLang));
                            count++;
                        }
                    }
                }
                catch (Exception exSearch)
                {
                    throw new InvalidOperationException(
                        $"Termbase 查询失败: {exSearch.Message}");
                }
            }
            else
            {
                throw new InvalidOperationException("未找到 Search 方法");
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    termbasePath = tbPath,
                    query = text,
                    sourceLang,
                    targetLang,
                    resultCount = results.Count,
                    results
                }
            };
        }

        private static object SerializeTermEntry(object entry, string sourceLang, string targetLang)
        {
            if (entry == null) return null;
            var type = entry.GetType();

            string sourceTerm = null, targetTerm = null, definition = null;
            try
            {
                var sourceProp = type.GetProperty("SourceTerm") ?? type.GetProperty("Source");
                sourceTerm = sourceProp?.GetValue(entry)?.ToString();
            }
            catch { }
            try
            {
                var targetProp = type.GetProperty("TargetTerm") ?? type.GetProperty("Target");
                targetTerm = targetProp?.GetValue(entry)?.ToString();
            }
            catch { }
            try
            {
                var defProp = type.GetProperty("Definition") ?? type.GetProperty("Description");
                definition = defProp?.GetValue(entry)?.ToString();
            }
            catch { }

            return new { source = sourceTerm, target = targetTerm, definition };
        }

        /// <summary>
        /// 从 Excel 导入术语到 termbase（ClosedXML 读取，按列映射）。
        /// params: termbase_path, excel_path, source_column, target_column,
        ///         source_lang, target_lang, definition_column?, start_row?, sheet_name?
        /// 列名支持 "A"/"B" 字母或 1/2 索引。
        /// </summary>
        public static CommandResponse ImportTermsFromExcel(JsonElement p)
        {
            var tbPath = RequireString(p, "termbase_path");
            var xlsxPath = RequireString(p, "excel_path");
            var sourceCol = RequireString(p, "source_column");
            var targetCol = RequireString(p, "target_column");
            var sourceLang = RequireString(p, "source_lang");
            var targetLang = RequireString(p, "target_lang");
            var defCol = GetString(p, "definition_column");
            var startRow = GetInt(p, "start_row", 2);
            var sheetName = GetString(p, "sheet_name");

            if (!File.Exists(tbPath))
                throw new FileNotFoundException($"Termbase 不存在: {tbPath}");
            if (!File.Exists(xlsxPath))
                throw new FileNotFoundException($"Excel 不存在: {xlsxPath}");

            // 使用 ClosedXML 读取 Excel
            var terms = new List<Dictionary<string, string>>();
            using (var workbook = new ClosedXML.Excel.XLWorkbook(xlsxPath))
            {
                var sheet = !string.IsNullOrEmpty(sheetName)
                    ? workbook.Worksheet(sheetName)
                    : workbook.Worksheet(1);

                int srcColIdx = ParseColIndex(sourceCol);
                int tgtColIdx = ParseColIndex(targetCol);
                int defColIdx = !string.IsNullOrEmpty(defCol) ? ParseColIndex(defCol) : 0;

                var lastRow = sheet.LastRowUsed()?.RowNumber() ?? startRow;
                for (int r = startRow; r <= lastRow; r++)
                {
                    var srcText = sheet.Cell(r, srcColIdx).GetString().Trim();
                    var tgtText = sheet.Cell(r, tgtColIdx).GetString().Trim();
                    var defText = defColIdx > 0 ? sheet.Cell(r, defColIdx).GetString().Trim() : null;

                    if (string.IsNullOrEmpty(srcText) || string.IsNullOrEmpty(tgtText))
                        continue;

                    var term = new Dictionary<string, string>
                    {
                        ["source"] = srcText,
                        ["target"] = tgtText
                    };
                    if (!string.IsNullOrEmpty(defText))
                        term["definition"] = defText;
                    terms.Add(term);
                }
            }

            if (terms.Count == 0)
                throw new InvalidOperationException("Excel 中未读取到有效术语行");

            // 通过 MultiTerm SDK 写入 termbase
            var localTbType = FindType("Sdl.MultiTerm.Client.Api.LocalTermbase")
                ?? FindType("Sdl.MultiTerm.Client.Api.Termbase");
            if (localTbType == null)
                throw new InvalidOperationException("未找到 MultiTerm Termbase API");

            object tb;
            var ctor = localTbType.GetConstructor(new[] { typeof(string) });
            tb = ctor.Invoke(new object[] { tbPath });

            var addEntryMethod = localTbType.GetMethods().FirstOrDefault(
                m => m.Name == "AddEntry" || m.Name == "AddConceptEntry" || m.Name == "Add");

            int added = 0;
            var errors = new List<string>();

            foreach (var term in terms)
            {
                try
                {
                    // 简化策略：构造最小 MultiTerm XML entry
                    var entryXml = BuildMtfEntry(term["source"], sourceLang,
                        term["target"], targetLang,
                        term.ContainsKey("definition") ? term["definition"] : null);

                    if (addEntryMethod != null)
                    {
                        // 尝试最常见的 signature
                        var paramTypes = addEntryMethod.GetParameters();
                        if (paramTypes.Length == 1 && paramTypes[0].ParameterType == typeof(string))
                        {
                            addEntryMethod.Invoke(tb, new object[] { entryXml });
                            added++;
                        }
                        else
                        {
                            errors.Add($"AddEntry signature 不兼容: {addEntryMethod}");
                            break;
                        }
                    }
                    else
                    {
                        errors.Add("未找到 AddEntry 方法");
                        break;
                    }
                }
                catch (Exception exAdd)
                {
                    errors.Add($"行写入失败: {exAdd.Message}");
                }
            }

            return new CommandResponse
            {
                Success = added > 0,
                Data = new
                {
                    termbasePath = tbPath,
                    excelPath = xlsxPath,
                    termsRead = terms.Count,
                    termsAdded = added,
                    errors
                }
            };
        }

        private static int ParseColIndex(string col)
        {
            if (string.IsNullOrEmpty(col)) return 1;
            if (int.TryParse(col, out var n)) return n;
            col = col.ToUpperInvariant();
            int result = 0;
            foreach (var c in col)
            {
                if (c < 'A' || c > 'Z') break;
                result = result * 26 + (c - 'A' + 1);
            }
            return result > 0 ? result : 1;
        }

        private static string BuildMtfEntry(
            string source, string sourceLang, string target, string targetLang, string definition)
        {
            var defXml = string.IsNullOrEmpty(definition) ? "" :
                $"<descrip type=\"Definition\">{System.Security.SecurityElement.Escape(definition)}</descrip>";

            return $@"<conceptGrp>
  {defXml}
  <languageGrp><language type=""{sourceLang}"" lang=""{sourceLang}""/><termGrp><term>{System.Security.SecurityElement.Escape(source)}</term></termGrp></languageGrp>
  <languageGrp><language type=""{targetLang}"" lang=""{targetLang}""/><termGrp><term>{System.Security.SecurityElement.Escape(target)}</term></termGrp></languageGrp>
</conceptGrp>";
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  OpenAI Provider for Trados Studio 集成
        // ═══════════════════════════════════════════════════════════════════════════

        // OpenAI Provider 的固定常量
        private const string OPENAI_PROVIDER_URI = "tradoscopilotopenai:///";
        private const string OPENAI_PROVIDER_SCHEME = "tradoscopilotopenai";

        // 配置文件路径
        private static string OpenAIConnectionsFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Trados AppStore", "OpenAI Provider for Trados Studio", "Settings", "Connections.xml");

        private static string OpenAIProviderSettingsFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Trados AppStore", "OpenAI Provider for Trados Studio", "Settings", "ProviderSettings.xml");

        // ─── POCO（按反编译源 1:1 复刻，仅作为 JSON 序列化载体）──────────

        private class OpenAIConnection
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Provider { get; set; }
            public string ApiKey { get; set; } = "";
            public string ReasoningEffort { get; set; }
            public string VerbosityLevel { get; set; }
            public string Endpoint { get; set; }
            public string Model { get; set; }
            public string ModelType { get; set; }
            public float Temperature { get; set; }
            public bool Selected { get; set; }
        }

        private class OpenAIPrompt
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string SystemText { get; set; }
            public string Text { get; set; }
            public bool IncludeComment { get; set; }
            public string CommentPrompt { get; set; }
            public bool Selected { get; set; }
            public int Order { get; set; }
        }

        private class OpenAIProviderOptions
        {
            public OpenAIPrompt Prompt { get; set; }
            public OpenAIConnection Connection { get; set; }
            public bool UseCachedResults { get; set; } = true;
            public bool UseTerminologyProvider { get; set; }
            public string TermbaseUri { get; set; }
            public int TermbaseSearchDepth { get; set; } = 200;
            public bool IncludeTags { get; set; } = true;
            public int TranslationMatchValue { get; set; }
            public string TranslationOriginType { get; set; } = "nmt";
            public bool IncludeTranslation { get; set; }
            public bool IgnoreTranslated { get; set; } = true;
        }

        private class OpenAIConnectionsFile
        {
            public List<OpenAIConnection> Connections { get; set; }
        }

        private class OpenAIProviderSettingsFile
        {
            public List<OpenAIPrompt> Prompts { get; set; }
        }

        // ─── 配置文件读取 ─────────────────────────────────────────────

        private static OpenAIConnection LoadOpenAIConnection(string connectionName)
        {
            if (!File.Exists(OpenAIConnectionsFilePath))
                throw new InvalidOperationException(
                    $"OpenAI Provider 配置文件未找到: {OpenAIConnectionsFilePath}\n" +
                    "请先在 Trados Studio 中安装并配置 OpenAI Provider for Trados Studio 插件。");

            var json = File.ReadAllText(OpenAIConnectionsFilePath);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var file = JsonSerializer.Deserialize<OpenAIConnectionsFile>(json, opts);
            if (file?.Connections == null || file.Connections.Count == 0)
                throw new InvalidOperationException("OpenAI Provider Connections.xml 中未找到任何 Connection。");

            var conn = file.Connections.FirstOrDefault(c =>
                string.Equals(c.Name, connectionName, StringComparison.OrdinalIgnoreCase));
            if (conn == null)
            {
                var available = string.Join(", ", file.Connections.Select(c => "\"" + c.Name + "\""));
                throw new ArgumentException(
                    $"未找到名为 \"{connectionName}\" 的 Connection。可用连接: [{available}]");
            }
            return conn;
        }

        private static OpenAIPrompt LoadOpenAIPrompt(string promptName)
        {
            if (string.IsNullOrEmpty(promptName))
            {
                // 用户未指定，构造默认 Prompt（与 Trados Studio UI 中"Default translation"等价）
                return new OpenAIPrompt
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = "Default translation",
                    Text = "Translate this 'Source' from {sourceLanguage} to {targetLanguage}.",
                    IncludeComment = false,
                    CommentPrompt = null,
                    Selected = true,
                    Order = 0
                };
            }

            if (!File.Exists(OpenAIProviderSettingsFilePath))
                throw new InvalidOperationException(
                    $"OpenAI Provider Settings 文件未找到: {OpenAIProviderSettingsFilePath}");

            var json = File.ReadAllText(OpenAIProviderSettingsFilePath);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var file = JsonSerializer.Deserialize<OpenAIProviderSettingsFile>(json, opts);
            if (file?.Prompts == null)
                throw new InvalidOperationException("ProviderSettings.xml 中未找到 Prompts。");

            var prompt = file.Prompts.FirstOrDefault(p =>
                string.Equals(p.Name, promptName, StringComparison.OrdinalIgnoreCase));
            if (prompt == null)
            {
                var available = string.Join(", ", file.Prompts.Select(p => "\"" + p.Name + "\""));
                throw new ArgumentException(
                    $"未找到名为 \"{promptName}\" 的 Prompt。可用 Prompt: [{available}]");
            }
            return prompt;
        }

        // ─── Windows Credential Manager（与 OpenAI Provider 内部 CredentialManager 同源）─

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct WIN_CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref WIN_CREDENTIAL cred, uint flags);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        private static void SaveWindowsCredential(string targetName, string secret)
        {
            var bytes = System.Text.Encoding.Unicode.GetBytes(secret ?? "");
            var blobPtr = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(bytes.Length);
            try
            {
                System.Runtime.InteropServices.Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
                var cred = new WIN_CREDENTIAL
                {
                    Type = 1u,                       // CRED_TYPE_GENERIC
                    TargetName = targetName,
                    CredentialBlob = blobPtr,
                    CredentialBlobSize = (uint)bytes.Length,
                    Persist = 2u,                    // CRED_PERSIST_LOCAL_MACHINE
                    UserName = ""
                };
                if (!CredWrite(ref cred, 0u))
                    throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(blobPtr);
            }
        }

        private static void DeleteWindowsCredential(string targetName)
        {
            // 静默忽略失败（不存在也算成功）
            CredDelete(targetName, 1u, 0u);
        }

        // ─── 项目 cascade 操作辅助 ───────────────────────────────────────

        private static List<Sdl.Core.Globalization.Language> GetTargetLanguages(
            FileBasedProject project, string targetLanguage)
        {
            var info = project.GetProjectInfo();
            if (string.IsNullOrEmpty(targetLanguage))
                return info.TargetLanguages.ToList();
            var lang = info.TargetLanguages.FirstOrDefault(l =>
                string.Equals(l.IsoAbbreviation, targetLanguage, StringComparison.OrdinalIgnoreCase) ||
                l.IsoAbbreviation.StartsWith(targetLanguage.Split('-')[0], StringComparison.OrdinalIgnoreCase));
            if (lang == null)
                throw new ArgumentException($"项目中未找到目标语言: {targetLanguage}");
            return new List<Sdl.Core.Globalization.Language> { lang };
        }

        private static int RemoveCascadeEntriesByScheme(
            TranslationProviderConfiguration config, string scheme)
        {
            var toRemove = config.Entries
                .Where(e => e.MainTranslationProvider?.Uri != null &&
                            string.Equals(e.MainTranslationProvider.Uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var e in toRemove) config.Entries.Remove(e);
            return toRemove.Count;
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  命令: add_openai_provider
        // ═══════════════════════════════════════════════════════════════════════════
        public static CommandResponse AddOpenAIProvider(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var connectionName = RequireString(p, "connection_name");
            var promptName = GetString(p, "prompt_name");
            var targetLanguage = GetString(p, "target_language");
            var penalty = GetInt(p, "penalty", 0);
            var placement = GetString(p, "placement") ?? "append";
            var aiMatchScore = GetInt(p, "ai_match_score", 75);
            var useTerminology = GetBool(p, "use_terminology_provider", false);
            var ignoreTranslated = GetBool(p, "ignore_translated", true);
            var includeTags = GetBool(p, "include_tags", true);
            var replace = GetBool(p, "replace", true);

            // 1. 读取 Studio 中已配置的 Connection 与 Prompt
            var connection = LoadOpenAIConnection(connectionName);
            var prompt = LoadOpenAIPrompt(promptName);

            if (string.IsNullOrEmpty(connection.ApiKey))
                throw new InvalidOperationException(
                    $"Connection \"{connectionName}\" 的 ApiKey 为空，请先在 Trados Studio 的 OpenAI Provider 设置中填入 API Key。");

            // 2. 构造 ProviderOptions（写入 .sdlproj state 字段时 ApiKey 留空，凭据走 Windows Credential Manager）
            var connectionForState = new OpenAIConnection
            {
                Id = connection.Id,
                Name = connection.Name,
                Provider = connection.Provider,
                ApiKey = "",   // .sdlproj 不存明文 API Key
                Endpoint = connection.Endpoint,
                Model = connection.Model,
                ModelType = connection.ModelType,
                Temperature = connection.Temperature,
                Selected = true,
                ReasoningEffort = connection.ReasoningEffort,
                VerbosityLevel = connection.VerbosityLevel
            };
            var promptForState = new OpenAIPrompt
            {
                Id = prompt.Id,
                Name = prompt.Name,
                Text = prompt.Text,
                IncludeComment = prompt.IncludeComment,
                CommentPrompt = prompt.CommentPrompt,
                Selected = true,
                Order = prompt.Order
            };
            var providerOptions = new OpenAIProviderOptions
            {
                Prompt = promptForState,
                Connection = connectionForState,
                UseCachedResults = true,
                UseTerminologyProvider = useTerminology,
                TermbaseUri = null,
                TermbaseSearchDepth = 200,
                IncludeTags = includeTags,
                TranslationMatchValue = aiMatchScore,
                TranslationOriginType = "nmt",
                IncludeTranslation = false,
                IgnoreTranslated = ignoreTranslated
            };
            var jsonOpts = new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            };
            var stateJson = JsonSerializer.Serialize(providerOptions, jsonOpts);

            // 3. 写入 Windows Credential Manager（与 OpenAI Provider 内部 CredentialManager 同 Target 命名）
            SaveWindowsCredential(OPENAI_PROVIDER_URI, connection.ApiKey);

            // 4. 注册到项目 cascade（项目级，与现有 add_tm 一致）
            var project = GetProject(projectPath);
            var languages = GetTargetLanguages(project, targetLanguage);
            var config = project.GetTranslationProviderConfiguration();

            if (replace)
                RemoveCascadeEntriesByScheme(config, OPENAI_PROVIDER_SCHEME);

            var uri = new Uri(OPENAI_PROVIDER_URI);

            // 4a. 注入项目级凭据 — 自动任务执行时 Trados 通过 project.Credentials 查询
            project.Credentials.AddCredential(uri, connection.ApiKey);
            // 用 reflection 兼容不同 Trados SDK 版本的 TranslationProviderReference 构造器
            var refType = typeof(TranslationProviderReference);
            TranslationProviderReference reference;
            var ctorWithUriAndState = refType.GetConstructor(new[] { typeof(Uri), typeof(string), typeof(bool) });
            if (ctorWithUriAndState != null)
            {
                reference = (TranslationProviderReference)ctorWithUriAndState.Invoke(new object[] { uri, stateJson, true });
            }
            else
            {
                var ctorWithUri = refType.GetConstructor(new[] { typeof(Uri) });
                reference = (TranslationProviderReference)ctorWithUri.Invoke(new object[] { uri });
                var stateProp = refType.GetProperty("State");
                if (stateProp != null && stateProp.CanWrite)
                    stateProp.SetValue(reference, stateJson);
                var enabledProp = refType.GetProperty("Enabled");
                if (enabledProp != null && enabledProp.CanWrite)
                    enabledProp.SetValue(reference, true);
            }

            var entry = new TranslationProviderCascadeEntry(
                reference,
                false,    // performUpdate: AI 不回写到 TM
                true,     // performNormalSearch
                false     // performConcordance
            );
            if (penalty > 0) entry.Penalty = penalty;

            if (string.Equals(placement, "prepend", StringComparison.OrdinalIgnoreCase))
                config.Entries.Insert(0, entry);
            else
                config.Entries.Add(entry);

            project.UpdateTranslationProviderConfiguration(config);
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    connectionName,
                    promptName = prompt.Name,
                    scheme = OPENAI_PROVIDER_SCHEME,
                    appliesToLanguages = languages.Select(l => l.IsoAbbreviation).ToList(),
                    placement,
                    stateBytes = stateJson.Length,
                    totalEntriesAfter = config.Entries.Count,
                    credentialPersisted = true
                }
            };
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  命令: list_translation_providers
        // ═══════════════════════════════════════════════════════════════════════════
        public static CommandResponse ListTranslationProviders(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var project = GetProject(projectPath);
            var config = project.GetTranslationProviderConfiguration();
            var allEntries = new List<object>();

            int idx = 0;
            foreach (var entry in config.Entries)
            {
                var uri = entry.MainTranslationProvider?.Uri;
                var scheme = uri?.Scheme ?? "";
                var stateProp = entry.MainTranslationProvider?.GetType().GetProperty("State");
                var state = stateProp?.GetValue(entry.MainTranslationProvider) as string ?? "";
                allEntries.Add(new
                {
                    index = idx++,
                    uri = uri?.ToString() ?? "",
                    scheme,
                    isAi = string.Equals(scheme, OPENAI_PROVIDER_SCHEME, StringComparison.OrdinalIgnoreCase),
                    performUpdate = entry.PerformUpdate,
                    performNormalSearch = entry.PerformNormalSearch,
                    performConcordanceSearch = entry.PerformConcordanceSearch,
                    penalty = entry.Penalty,
                    stateExcerpt = state.Length > 200 ? state.Substring(0, 200) + "..." : state
                });
            }

            return new CommandResponse
            {
                Success = true,
                Data = new { totalEntries = allEntries.Count, entries = allEntries }
            };
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  命令: remove_translation_provider
        // ═══════════════════════════════════════════════════════════════════════════
        public static CommandResponse RemoveTranslationProvider(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var uriArg = GetString(p, "uri");
            var scheme = GetString(p, "scheme");

            if (string.IsNullOrEmpty(uriArg) && string.IsNullOrEmpty(scheme))
                throw new ArgumentException("必须提供 uri 或 scheme 至少一个");

            var project = GetProject(projectPath);
            var config = project.GetTranslationProviderConfiguration();
            var removedDetails = new List<object>();

            var toRemove = config.Entries.Where(e =>
            {
                var u = e.MainTranslationProvider?.Uri;
                if (u == null) return false;
                if (!string.IsNullOrEmpty(uriArg) && string.Equals(u.ToString(), uriArg, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(scheme) && string.Equals(u.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
                    return true;
                return false;
            }).ToList();

            foreach (var e in toRemove)
            {
                removedDetails.Add(new { uri = e.MainTranslationProvider.Uri.ToString() });
                config.Entries.Remove(e);
            }

            if (toRemove.Count > 0)
                project.UpdateTranslationProviderConfiguration(config);

            // 同时清理 Windows Credential（仅当移除的是 OpenAI Provider 时）
            if (string.Equals(scheme, OPENAI_PROVIDER_SCHEME, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(uriArg) && uriArg.StartsWith(OPENAI_PROVIDER_SCHEME + ":", StringComparison.OrdinalIgnoreCase)))
            {
                DeleteWindowsCredential(OPENAI_PROVIDER_URI);
            }

            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new { totalRemoved = toRemove.Count, removed = removedDetails }
            };
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  命令: translate_sdlxliff_with_openai （单文件封装）
        // ═══════════════════════════════════════════════════════════════════════════
        public static CommandResponse TranslateSdlxliffWithOpenAI(JsonElement p)
        {
            var sdlxliffPath = RequireString(p, "sdlxliff_path");
            var sourceLanguage = RequireString(p, "source_language");
            var targetLanguage = RequireString(p, "target_language");
            var connectionName = RequireString(p, "connection_name");
            var tmPath = GetString(p, "tm_path");
            var promptName = GetString(p, "prompt_name");
            var aiMatchScore = GetInt(p, "ai_match_score", 75);
            var minMatchScore = GetInt(p, "min_match_score", 75);
            var keepTemp = GetBool(p, "keep_temp_project", false);
            var outputSuffix = GetString(p, "output_suffix");

            if (!File.Exists(sdlxliffPath))
                throw new FileNotFoundException($"SDLXLIFF 文件不存在: {sdlxliffPath}");

            // 1. 创建临时项目目录
            var srcDir = Path.GetDirectoryName(sdlxliffPath);
            var tempRoot = Path.Combine(srcDir, "_trados_mcp_temp", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
            Directory.CreateDirectory(tempRoot);
            var projectName = "tmp_" + Path.GetFileNameWithoutExtension(sdlxliffPath);
            var projectFolder = Path.Combine(tempRoot, projectName);

            try
            {
                // 2. 创建项目
                var createParams = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    project_name = projectName,
                    project_folder = projectFolder,
                    source_language = sourceLanguage,
                    target_languages = new[] { targetLanguage },
                    source_files = new[] { sdlxliffPath }
                })).RootElement;
                var createResp = CreateProject(createParams);
                if (!createResp.Success) return createResp;

                var sdlprojPath = Directory.GetFiles(projectFolder, "*.sdlproj").FirstOrDefault();
                if (sdlprojPath == null)
                    throw new InvalidOperationException("临时项目创建后未找到 .sdlproj 文件");

                // 3. 添加 TM（可选）
                if (!string.IsNullOrEmpty(tmPath) && File.Exists(tmPath))
                {
                    var addTmParams = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        project_path = sdlprojPath,
                        tm_path = tmPath,
                        perform_update = false,
                        perform_concordance = true,
                        penalty = 0
                    })).RootElement;
                    AddTm(addTmParams);
                }

                // 4. 添加 OpenAI Provider
                var addOpenAIParams = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    project_path = sdlprojPath,
                    connection_name = connectionName,
                    prompt_name = promptName,
                    target_language = targetLanguage,
                    ai_match_score = aiMatchScore,
                    placement = "append",
                    replace = true
                })).RootElement;
                var addProvResp = AddOpenAIProvider(addOpenAIParams);
                if (!addProvResp.Success) return addProvResp;

                // 5. 运行 pre_translate
                var preTransParams = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    project_path = sdlprojPath,
                    target_language = targetLanguage,
                    min_match_score = minMatchScore,
                    prepare_first = true
                })).RootElement;
                var preResp = PreTranslate(preTransParams);
                if (!preResp.Success) return preResp;

                // 6. 找到翻译后的 sdlxliff 并复制回输出位置
                var translatedSdlxliff = Directory.GetFiles(projectFolder, "*.sdlxliff", System.IO.SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(Path.GetFileName(sdlxliffPath), StringComparison.OrdinalIgnoreCase));
                if (translatedSdlxliff == null)
                    throw new InvalidOperationException("无法在临时项目中定位翻译后的 sdlxliff 文件");

                string outputPath;
                if (string.IsNullOrEmpty(outputSuffix))
                {
                    outputPath = sdlxliffPath;  // 覆盖原文件
                }
                else
                {
                    var dir = Path.GetDirectoryName(sdlxliffPath);
                    var baseName = Path.GetFileNameWithoutExtension(sdlxliffPath);
                    // 处理 *.lang.sdlxliff 这种二级扩展
                    var realBase = baseName.EndsWith(".sdlxliff", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileNameWithoutExtension(baseName) : baseName;
                    outputPath = Path.Combine(dir, realBase + outputSuffix + Path.GetExtension(sdlxliffPath));
                }
                File.Copy(translatedSdlxliff, outputPath, overwrite: true);

                // 7. 清理临时项目（释放 FileBasedProject 引用以便删除）
                CloseProject(sdlprojPath);

                string tempProjectKept = null;
                if (keepTemp)
                {
                    tempProjectKept = projectFolder;
                }
                else
                {
                    try { Directory.Delete(tempRoot, recursive: true); }
                    catch { /* 忽略删除失败 */ }
                }

                return new CommandResponse
                {
                    Success = true,
                    Data = new
                    {
                        outputPath,
                        sourceFile = sdlxliffPath,
                        connectionName,
                        targetLanguage,
                        tempProject = tempProjectKept
                    }
                };
            }
            catch
            {
                if (!keepTemp)
                {
                    try { Directory.Delete(tempRoot, recursive: true); } catch { }
                }
                throw;
            }
        }

        // 释放并从缓存中移除项目（用于 TranslateSdlxliffWithOpenAI 清理临时项目）
        private static void CloseProject(string projectPath)
        {
            var key = Path.GetFullPath(projectPath);
            if (OpenProjects.TryGetValue(key, out var proj))
            {
                try { proj.Save(); } catch { }
                OpenProjects.Remove(key);
            }
        }

        // ─── QA / 验证 ──────────────────────────────────────────────

        /// <summary>
        /// 运行 QA 验证器（标签/数字/术语一致性等）并返回结构化结果。
        /// params: project_path, target_language?
        /// </summary>
        public static CommandResponse RunQaCheck(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");
            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);
            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            var task = project.RunAutomaticTask(fileIds, AutomaticTaskTemplateIds.VerifyFiles);
            project.Save();

            var messageList = new List<object>();
            var levelCounts = new Dictionary<string, int>();

            if (task.Messages != null)
            {
                foreach (var m in task.Messages)
                {
                    var lvl = m.Level.ToString();
                    messageList.Add(new
                    {
                        level = lvl,
                        source = m.Source,
                        file = m.ProjectFileName,
                        message = m.Message,
                        exception = m.Exception?.Message
                    });
                    if (!levelCounts.ContainsKey(lvl)) levelCounts[lvl] = 0;
                    levelCounts[lvl]++;
                }
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    taskStatus = task.Status.ToString(),
                    messageCount = messageList.Count,
                    levelCounts,
                    messages = messageList
                }
            };
        }

        // ─── 双语审校导出/导入 ─────────────────────────────────────

        /// <summary>
        /// 导出双语审校 Word 文档（.docx）。
        /// params: project_path, target_language?, output_folder?, file_name_prefix?, overwrite?
        /// </summary>
        public static CommandResponse BilingualExport(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");
            var outputFolder = GetString(p, "output_folder");
            var prefix = GetString(p, "file_name_prefix");
            var overwrite = GetBool(p, "overwrite", true);

            var project = GetProject(projectPath);
            var fileIds = GetTargetFileIds(project, targetLang);
            if (fileIds.Length == 0)
                throw new InvalidOperationException("没有目标语言文件");

            // 决定输出目录（用户指定优先；否则使用项目目录 \BilingualReview\）
            if (string.IsNullOrEmpty(outputFolder))
            {
                var projInfo = project.GetProjectInfo();
                outputFolder = Path.Combine(projInfo.LocalProjectFolder, "BilingualReview");
            }
            Directory.CreateDirectory(outputFolder);

            // 配置导出设置
            var settings = project.GetSettings();
            var exportSettings = settings.GetSettingsGroup<ExportForReviewTaskSettings>();
            exportSettings.Location.Value = outputFolder;
            if (!string.IsNullOrEmpty(prefix))
                exportSettings.FileNamePrefix.Value = prefix;
            exportSettings.OverwriteExisting.Value = overwrite;
            project.UpdateSettings(settings);

            // 记录任务开始时刻，以扫描新生成的文件
            var startTime = DateTime.UtcNow.AddSeconds(-2);

            var task = project.RunAutomaticTask(fileIds, AutomaticTaskTemplateIds.ExportForBilingualReview);
            project.Save();

            // 扫描输出目录里新生成的 .docx 文件
            var generated = new List<string>();
            try
            {
                foreach (var f in Directory.GetFiles(outputFolder, "*.docx", System.IO.SearchOption.AllDirectories))
                {
                    var info = new FileInfo(f);
                    if (info.LastWriteTimeUtc >= startTime)
                        generated.Add(f);
                }
            }
            catch { }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    taskStatus = task.Status.ToString(),
                    outputFolder,
                    generatedCount = generated.Count,
                    generated,
                    messages = task.Messages?.Select(m => new
                    {
                        level = m.Level.ToString(),
                        message = m.Message
                    }).ToArray()
                }
            };
        }

        /// <summary>
        /// 导入审校后的双语 Word 文档，回灌到 SDLXLIFF。
        /// params: project_path, target_language?, mappings? (list of {docx, sdlxliff}), review_folder? (auto-scan)
        /// </summary>
        public static CommandResponse BilingualImport(JsonElement p)
        {
            var projectPath = RequireString(p, "project_path");
            var targetLang = GetString(p, "target_language");
            var reviewFolder = GetString(p, "review_folder");

            var project = GetProject(projectPath);
            var projInfo = project.GetProjectInfo();
            var projectGuid = projInfo.Id;

            // 收集目标语言文件清单（用于映射匹配）
            var allLangs = string.IsNullOrEmpty(targetLang)
                ? projInfo.TargetLanguages.ToArray()
                : new[] { MakeLanguage(targetLang) };

            var sdlxliffByName = new Dictionary<string, ProjectFile>(StringComparer.OrdinalIgnoreCase);
            var sdlxliffAll = new List<ProjectFile>();
            foreach (var lang in allLangs)
            {
                foreach (var f in project.GetTargetLanguageFiles(lang))
                {
                    sdlxliffAll.Add(f);
                    var key = Path.GetFileNameWithoutExtension(f.Name);
                    sdlxliffByName[key] = f;
                }
            }

            // 解析 mappings：(1) 用户显式提供；(2) 否则扫描 review_folder 下 .docx 按文件名前缀匹配
            var mappings = new List<ExternalReviewMappingItem>();
            var resolved = new List<object>();

            if (p.TryGetProperty("mappings", out var mapsProp) && mapsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in mapsProp.EnumerateArray())
                {
                    var docx = item.TryGetProperty("docx", out var d) ? d.GetString() : null;
                    var sdlxliff = item.TryGetProperty("sdlxliff", out var s) ? s.GetString() : null;
                    if (string.IsNullOrEmpty(docx) || string.IsNullOrEmpty(sdlxliff)) continue;
                    if (!File.Exists(docx)) continue;
                    mappings.Add(new ExternalReviewMappingItem(sdlxliff, projectGuid, docx));
                    resolved.Add(new { docx, sdlxliff });
                }
            }
            else
            {
                if (string.IsNullOrEmpty(reviewFolder))
                    reviewFolder = Path.Combine(projInfo.LocalProjectFolder, "BilingualReview");
                if (!Directory.Exists(reviewFolder))
                    throw new DirectoryNotFoundException($"审校目录不存在: {reviewFolder}");

                foreach (var docx in Directory.GetFiles(reviewFolder, "*.docx", System.IO.SearchOption.AllDirectories))
                {
                    var docxBase = Path.GetFileNameWithoutExtension(docx);
                    // Trados 导出命名通常是 <prefix><originalName>.review 之类；用包含匹配尝试
                    ProjectFile match = null;
                    foreach (var f in sdlxliffAll)
                    {
                        var sdlBase = Path.GetFileNameWithoutExtension(f.Name);
                        // 去掉常见后缀
                        var sdlBaseCore = sdlBase;
                        if (sdlBaseCore.EndsWith(".sdlxliff", StringComparison.OrdinalIgnoreCase))
                            sdlBaseCore = sdlBaseCore.Substring(0, sdlBaseCore.Length - 9);
                        if (docxBase.IndexOf(sdlBaseCore, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            match = f;
                            break;
                        }
                    }
                    if (match != null)
                    {
                        mappings.Add(new ExternalReviewMappingItem(match.LocalFilePath, projectGuid, docx));
                        resolved.Add(new { docx, sdlxliff = match.LocalFilePath });
                    }
                }
            }

            if (mappings.Count == 0)
                throw new InvalidOperationException("未能解析任何 docx→sdlxliff 映射。请提供 mappings 或确认审校目录中存在匹配的 .docx 文件。");

            // 配置导入设置
            var settings = project.GetSettings();
            var importSettings = settings.GetSettingsGroup<ImportFromReviewTaskSettings>();
            importSettings.ExternalReviewMappingItems.Value = mappings;
            project.UpdateSettings(settings);

            var fileIds = mappings
                .Select(m => sdlxliffAll.FirstOrDefault(f =>
                    string.Equals(f.LocalFilePath, m.XliffFilePath, StringComparison.OrdinalIgnoreCase))?.Id)
                .Where(id => id.HasValue)
                .Select(id => id.Value)
                .Distinct()
                .ToArray();

            if (fileIds.Length == 0)
                throw new InvalidOperationException("映射中的 sdlxliff 路径未匹配到项目内文件。");

            var task = project.RunAutomaticTask(fileIds, AutomaticTaskTemplateIds.UpdateFromExternalReview);
            project.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    taskStatus = task.Status.ToString(),
                    mappingCount = mappings.Count,
                    resolved,
                    messages = task.Messages?.Select(m => new
                    {
                        level = m.Level.ToString(),
                        message = m.Message
                    }).ToArray()
                }
            };
        }

        // ─── TM 过滤助手 ────────────────────────────────────────────

        private class TuFilter
        {
            public Regex SourceRegex, TargetRegex;
            public string SourceContains, TargetContains;
            public DateTime? CreatedAfter, CreatedBefore, ChangedAfter, ChangedBefore;
            public string CreatedBy, ChangedBy;
            public Dictionary<string, string> FieldEquals;
            public string SourceLang, TargetLang;

            public bool Matches(TranslationUnit tu)
            {
                var src = tu.SourceSegment?.ToPlain() ?? "";
                var tgt = tu.TargetSegment?.ToPlain() ?? "";

                if (SourceRegex != null && !SourceRegex.IsMatch(src)) return false;
                if (TargetRegex != null && !TargetRegex.IsMatch(tgt)) return false;
                if (SourceContains != null && src.IndexOf(SourceContains, StringComparison.OrdinalIgnoreCase) < 0) return false;
                if (TargetContains != null && tgt.IndexOf(TargetContains, StringComparison.OrdinalIgnoreCase) < 0) return false;

                var sys = tu.SystemFields;
                if (sys != null)
                {
                    if (CreatedAfter.HasValue && sys.CreationDate < CreatedAfter) return false;
                    if (CreatedBefore.HasValue && sys.CreationDate > CreatedBefore) return false;
                    if (ChangedAfter.HasValue && sys.ChangeDate < ChangedAfter) return false;
                    if (ChangedBefore.HasValue && sys.ChangeDate > ChangedBefore) return false;
                    if (!string.IsNullOrEmpty(CreatedBy)
                        && !string.Equals(sys.CreationUser, CreatedBy, StringComparison.OrdinalIgnoreCase)) return false;
                    if (!string.IsNullOrEmpty(ChangedBy)
                        && !string.Equals(sys.ChangeUser, ChangedBy, StringComparison.OrdinalIgnoreCase)) return false;
                }

                if (FieldEquals != null && FieldEquals.Count > 0)
                {
                    foreach (var kv in FieldEquals)
                    {
                        bool hit = false;
                        if (tu.FieldValues != null)
                        {
                            foreach (var fv in tu.FieldValues)
                            {
                                if (!fv.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase)) continue;
                                var s = fv.ToString() ?? "";
                                if (s.IndexOf(kv.Value, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    hit = true;
                                    break;
                                }
                            }
                        }
                        if (!hit) return false;
                    }
                }
                return true;
            }
        }

        private static TuFilter ParseFilter(JsonElement p)
        {
            var f = new TuFilter();
            f.SourceContains = GetString(p, "source_contains");
            f.TargetContains = GetString(p, "target_contains");
            var srcRe = GetString(p, "source_regex");
            var tgtRe = GetString(p, "target_regex");
            if (!string.IsNullOrEmpty(srcRe)) f.SourceRegex = new Regex(srcRe, RegexOptions.IgnoreCase);
            if (!string.IsNullOrEmpty(tgtRe)) f.TargetRegex = new Regex(tgtRe, RegexOptions.IgnoreCase);
            f.CreatedAfter = ParseDate(GetString(p, "created_after"));
            f.CreatedBefore = ParseDate(GetString(p, "created_before"));
            f.ChangedAfter = ParseDate(GetString(p, "changed_after"));
            f.ChangedBefore = ParseDate(GetString(p, "changed_before"));
            f.CreatedBy = GetString(p, "created_by");
            f.ChangedBy = GetString(p, "changed_by");
            f.SourceLang = GetString(p, "source_language");
            f.TargetLang = GetString(p, "target_language");

            if (p.TryGetProperty("field_equals", out var fe) && fe.ValueKind == JsonValueKind.Object)
            {
                f.FieldEquals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in fe.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        f.FieldEquals[prop.Name] = prop.Value.GetString();
                }
            }
            return f;
        }

        private static DateTime? ParseDate(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;
            return null;
        }

        private static FileBasedTranslationMemoryLanguageDirection GetTmDirection(
            FileBasedTranslationMemory tm, string srcLang, string tgtLang)
        {
            var dir = (FileBasedTranslationMemoryLanguageDirection)tm.LanguageDirection;
            if (string.IsNullOrEmpty(srcLang) && string.IsNullOrEmpty(tgtLang))
                return dir;
            var dirSrc = dir.SourceLanguage.Name;
            var dirTgt = dir.TargetLanguage.Name;
            if ((srcLang == null || string.Equals(srcLang, dirSrc, StringComparison.OrdinalIgnoreCase))
                && (tgtLang == null || string.Equals(tgtLang, dirTgt, StringComparison.OrdinalIgnoreCase)))
                return dir;
            throw new ArgumentException($"TM 语言对 {dirSrc}->{dirTgt} 与请求 {srcLang}->{tgtLang} 不一致");
        }

        // ─── TM 合并 ───────────────────────────────────────────────

        /// <summary>
        /// 合并多个源 TM 到一个目标 TM。
        /// params: source_tms (string[]), target_tm, batch_size?, overwrite_existing?
        /// </summary>
        public static CommandResponse MergeTms(JsonElement p)
        {
            var sources = GetStringArray(p, "source_tms");
            var target = RequireString(p, "target_tm");
            var batchSize = GetInt(p, "batch_size", 100);
            var overwrite = GetBool(p, "overwrite_existing", false);

            if (sources.Length == 0)
                throw new ArgumentException("source_tms 不能为空");
            if (!File.Exists(target))
                throw new FileNotFoundException($"目标 TM 不存在（请先 create_tm 创建）: {target}");

            var tgtTm = new FileBasedTranslationMemory(target);
            var tgtDir = (FileBasedTranslationMemoryLanguageDirection)tgtTm.LanguageDirection;
            var tgtSrcLang = tgtDir.SourceLanguage.Name;
            var tgtTgtLang = tgtDir.TargetLanguage.Name;

            var importSettings = new ImportSettings
            {
                CheckMatchingSublanguages = false,
                IncrementUsageCount = false,
                NewFields = ImportSettings.NewFieldsOption.AddToSetup,
                PlainText = false,
                ExistingFieldsUpdateMode = ImportSettings.FieldUpdateMode.Merge,
                ExistingTUsUpdateMode = overwrite
                    ? ImportSettings.TUUpdateMode.Overwrite
                    : ImportSettings.TUUpdateMode.LeaveUnchanged,
            };

            int totalAdded = 0;
            var fileStats = new List<object>();

            foreach (var srcPath in sources)
            {
                if (!File.Exists(srcPath))
                {
                    fileStats.Add(new { tm = srcPath, error = "TM 文件不存在" });
                    continue;
                }
                var srcTm = new FileBasedTranslationMemory(srcPath);
                var srcDir = (FileBasedTranslationMemoryLanguageDirection)srcTm.LanguageDirection;
                var srcSrcLang = srcDir.SourceLanguage.Name;
                var srcTgtLang = srcDir.TargetLanguage.Name;

                if (!string.Equals(srcSrcLang, tgtSrcLang, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(srcTgtLang, tgtTgtLang, StringComparison.OrdinalIgnoreCase))
                {
                    fileStats.Add(new
                    {
                        tm = srcPath,
                        error = $"语言对不匹配 ({srcSrcLang}->{srcTgtLang} vs 目标 {tgtSrcLang}->{tgtTgtLang})"
                    });
                    continue;
                }

                int srcAdded = 0;
                var iter = new RegularIterator(batchSize);
                TranslationUnit[] tus;
                while ((tus = srcDir.GetTranslationUnits(ref iter)) != null && tus.Length > 0)
                {
                    tgtDir.AddTranslationUnits(tus, importSettings);
                    srcAdded += tus.Length;
                }

                fileStats.Add(new { tm = srcPath, added = srcAdded });
                totalAdded += srcAdded;
            }

            tgtTm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    target,
                    sourceCount = sources.Length,
                    totalAdded,
                    overwrite,
                    files = fileStats
                }
            };
        }

        // ─── TM 过滤搜索 ────────────────────────────────────────────

        /// <summary>
        /// 按过滤条件搜索 TM 中的 TU。
        /// params: tm_path, batch_size?, max_results?, source_contains?, target_contains?,
        ///         source_regex?, target_regex?, created_after?, created_before?,
        ///         changed_after?, changed_before?, created_by?, changed_by?, field_equals?
        /// </summary>
        public static CommandResponse TmFilterSearch(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var batchSize = GetInt(p, "batch_size", 100);
            var maxResults = GetInt(p, "max_results", 200);
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var filter = ParseFilter(p);
            var dir = GetTmDirection(tm, filter.SourceLang, filter.TargetLang);

            var matches = new List<object>();
            var iter = new RegularIterator(batchSize);
            TranslationUnit[] tus;
            int scanned = 0;

            while ((tus = dir.GetTranslationUnits(ref iter)) != null && tus.Length > 0)
            {
                foreach (var tu in tus)
                {
                    scanned++;
                    if (!filter.Matches(tu)) continue;
                    if (matches.Count >= maxResults) continue;
                    matches.Add(new
                    {
                        resourceId = tu.ResourceId?.Id.ToString(),
                        source = tu.SourceSegment?.ToPlain() ?? "",
                        target = tu.TargetSegment?.ToPlain() ?? "",
                        createdBy = tu.SystemFields?.CreationUser,
                        createdDate = tu.SystemFields?.CreationDate.ToString("o"),
                        changedBy = tu.SystemFields?.ChangeUser,
                        changedDate = tu.SystemFields?.ChangeDate.ToString("o"),
                        fields = tu.FieldValues?.Select(fv => new
                        {
                            name = fv.Name,
                            value = fv.ToString()
                        }).ToArray()
                    });
                }
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    scanned,
                    matched = matches.Count,
                    truncated = matches.Count >= maxResults,
                    results = matches
                }
            };
        }

        // ─── TM 过滤删除 ────────────────────────────────────────────

        /// <summary>
        /// 按过滤条件删除 TM 中的 TU。dry_run=true 时仅返回拟删除数量。
        /// params: tm_path, dry_run? (default true), batch_size?, [filter params...]
        /// </summary>
        public static CommandResponse DeleteTmEntries(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var dryRun = GetBool(p, "dry_run", true);
            var batchSize = GetInt(p, "batch_size", 100);
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var filter = ParseFilter(p);
            var dir = GetTmDirection(tm, filter.SourceLang, filter.TargetLang);

            var toDelete = new List<PersistentObjectToken>();
            var samples = new List<object>();
            var iter = new RegularIterator(batchSize);
            TranslationUnit[] tus;
            int scanned = 0;

            while ((tus = dir.GetTranslationUnits(ref iter)) != null && tus.Length > 0)
            {
                foreach (var tu in tus)
                {
                    scanned++;
                    if (!filter.Matches(tu)) continue;
                    toDelete.Add(tu.ResourceId);
                    if (samples.Count < 20)
                    {
                        samples.Add(new
                        {
                            source = tu.SourceSegment?.ToPlain() ?? "",
                            target = tu.TargetSegment?.ToPlain() ?? ""
                        });
                    }
                }
            }

            int deleted = 0;
            if (!dryRun && toDelete.Count > 0)
            {
                const int deleteBatch = 500;
                for (int i = 0; i < toDelete.Count; i += deleteBatch)
                {
                    var slice = toDelete.Skip(i).Take(deleteBatch).ToArray();
                    dir.DeleteTranslationUnits(slice);
                    deleted += slice.Length;
                }
                tm.Save();
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    dryRun,
                    scanned,
                    matched = toDelete.Count,
                    deleted,
                    samples
                }
            };
        }

        // ─── 过滤导出 TMX ──────────────────────────────────────────

        /// <summary>
        /// 按过滤条件导出 TMX。匹配的 TU 写入临时 TM 后再调用标准 TMX 导出器。
        /// params: tm_path, output_path, batch_size?, [filter params...]
        /// </summary>
        public static CommandResponse ExportTmxWithFilter(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var outputPath = RequireString(p, "output_path");
            var batchSize = GetInt(p, "batch_size", 100);
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 文件不存在: {tmPath}");

            var outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            var srcTm = new FileBasedTranslationMemory(tmPath);
            var filter = ParseFilter(p);
            var srcDir = GetTmDirection(srcTm, filter.SourceLang, filter.TargetLang);

            // 创建临时 TM
            var tmpTmPath = Path.Combine(
                Path.GetTempPath(),
                $"trados_filter_{Guid.NewGuid():N}.sdltm");

            FileBasedTranslationMemory tmpTm = null;
            try
            {
                tmpTm = new FileBasedTranslationMemory(
                    tmpTmPath,
                    "Filtered export temp TM",
                    srcDir.SourceLanguage,
                    srcDir.TargetLanguage,
                    srcTm.FuzzyIndexes,
                    srcTm.Recognizers,
                    srcTm.TokenizerFlags,
                    srcTm.WordCountFlags);

                // 复制字段定义
                foreach (var fd in srcTm.FieldDefinitions)
                {
                    if (!tmpTm.FieldDefinitions.Any(x => x.Name == fd.Name))
                        tmpTm.FieldDefinitions.Add(fd);
                }
                tmpTm.Save();

                var tmpDir = (FileBasedTranslationMemoryLanguageDirection)tmpTm.LanguageDirection;
                var importSettings = new ImportSettings
                {
                    CheckMatchingSublanguages = false,
                    IncrementUsageCount = false,
                };

                int scanned = 0, matched = 0;
                var iter = new RegularIterator(batchSize);
                TranslationUnit[] tus;
                var batch = new List<TranslationUnit>(batchSize);

                while ((tus = srcDir.GetTranslationUnits(ref iter)) != null && tus.Length > 0)
                {
                    foreach (var tu in tus)
                    {
                        scanned++;
                        if (!filter.Matches(tu)) continue;
                        batch.Add(tu);
                        matched++;
                        if (batch.Count >= batchSize)
                        {
                            tmpDir.AddTranslationUnits(batch.ToArray(), importSettings);
                            batch.Clear();
                        }
                    }
                }
                if (batch.Count > 0)
                    tmpDir.AddTranslationUnits(batch.ToArray(), importSettings);

                tmpTm.Save();

                // 导出 TMX
                var exporter = new TranslationMemoryExporter(tmpDir);
                exporter.Export(outputPath, true);

                return new CommandResponse
                {
                    Success = true,
                    Data = new
                    {
                        tmPath,
                        outputPath,
                        scanned,
                        matched,
                        exported = true
                    }
                };
            }
            finally
            {
                tmpTm = null;
                try { if (File.Exists(tmpTmPath)) File.Delete(tmpTmPath); } catch { }
            }
        }

        // ─── 术语库导出 Excel ──────────────────────────────────────

        /// <summary>
        /// 把 .sdltb 术语库导出到 .xlsx。每个 entry 一行；每种语言一列；
        /// 同一 entry 内多个 term 用 " | " 连接。
        /// params: termbase_path, output_path, languages? (默认导出全部)
        /// </summary>
        public static CommandResponse ExportTermbaseToExcel(JsonElement p)
        {
            var tbPath = RequireString(p, "termbase_path");
            var outputPath = RequireString(p, "output_path");
            var langFilter = GetStringArray(p, "languages");

            if (!File.Exists(tbPath))
                throw new FileNotFoundException($"Termbase 不存在: {tbPath}");

            var outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            var repoType = FindType("Sdl.MultiTerm.Client.Api.LocalRepository");
            if (repoType == null)
                throw new InvalidOperationException("未找到 MultiTerm LocalRepository API");
            var repo = Activator.CreateInstance(repoType);
            var addMethod = repoType.GetMethod("Add", new[] { typeof(string) });
            if (addMethod == null)
                throw new InvalidOperationException("LocalRepository.Add(string) 不可用");
            var tb = addMethod.Invoke(repo, new object[] { tbPath });
            if (tb == null)
                throw new InvalidOperationException($"打开 termbase 失败: {tbPath}");

            // 连接 termbase
            var connectMethod = tb.GetType().GetMethod("Connect", Type.EmptyTypes);
            try { connectMethod?.Invoke(tb, null); } catch { /* 已连接时忽略 */ }

            var localTbType = tb.GetType();

            int entryCount = 0;
            try
            {
                var entryCountProp = localTbType.GetProperty("EntryCount");
                if (entryCountProp != null)
                    entryCount = Convert.ToInt32(entryCountProp.GetValue(tb));
            }
            catch (Exception exEc)
            {
                // 部分 termbase 在 EntryCount 上抛异常；记录但不阻断
                Console.Error.WriteLine($"[ExportTermbaseToExcel] EntryCount 获取失败: {exEc.InnerException?.Message ?? exEc.Message}");
            }
            int maxIdGuess = Math.Max(entryCount * 3, 5000);

            var getEntry = localTbType.GetMethods()
                .Where(m => m.Name == "GetEntry")
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
            if (getEntry == null)
                throw new InvalidOperationException("未找到 Termbase.GetEntry 方法");

            // 收集所有 entry 数据：langCode -> term 列表
            var rows = new List<Dictionary<string, List<string>>>();
            var langSet = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var filterSet = langFilter.Length > 0
                ? new HashSet<string>(langFilter, StringComparer.OrdinalIgnoreCase)
                : null;

            int consecutiveMisses = 0;
            int found = 0;
            for (int id = 1; id <= maxIdGuess; id++)
            {
                object entry = null;
                try
                {
                    entry = getEntry.GetParameters().Length == 1
                        ? getEntry.Invoke(tb, new object[] { id })
                        : getEntry.Invoke(tb, new object[] { id, null });
                }
                catch { entry = null; }

                if (entry == null)
                {
                    consecutiveMisses++;
                    // 连续 200 次 miss 且已找到至少 entryCount 个，提前结束
                    if (consecutiveMisses > 200 && found >= entryCount) break;
                    continue;
                }
                consecutiveMisses = 0;

                // 读取 entry.Indexes
                var indexesProp = entry.GetType().GetProperty("Indexes");
                var indexes = indexesProp?.GetValue(entry) as System.Collections.IEnumerable;
                if (indexes == null) continue;

                var row = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var idx in indexes)
                {
                    var localeProp = idx.GetType().GetProperty("Locale");
                    var termsProp = idx.GetType().GetProperty("Terms");
                    var locale = localeProp?.GetValue(idx) as string;
                    if (string.IsNullOrEmpty(locale)) continue;
                    if (filterSet != null && !filterSet.Contains(locale)) continue;

                    var terms = termsProp?.GetValue(idx) as System.Collections.IEnumerable;
                    if (terms == null) continue;
                    var termValues = new List<string>();
                    foreach (var t in terms)
                    {
                        var valProp = t.GetType().GetProperty("Value");
                        var v = valProp?.GetValue(t) as string;
                        if (!string.IsNullOrEmpty(v)) termValues.Add(v);
                    }
                    if (termValues.Count == 0) continue;

                    langSet.Add(locale);
                    if (!row.ContainsKey(locale)) row[locale] = new List<string>();
                    row[locale].AddRange(termValues);
                }

                if (row.Count > 0)
                {
                    rows.Add(row);
                    found++;
                }
            }

            // 写 xlsx
            var langCols = langSet.ToList();
            using (var wb = new ClosedXML.Excel.XLWorkbook())
            {
                var sheet = wb.Worksheets.Add("Terms");
                sheet.Cell(1, 1).Value = "EntryNo";
                for (int i = 0; i < langCols.Count; i++)
                    sheet.Cell(1, i + 2).Value = langCols[i];

                for (int r = 0; r < rows.Count; r++)
                {
                    sheet.Cell(r + 2, 1).Value = r + 1;
                    for (int c = 0; c < langCols.Count; c++)
                    {
                        if (rows[r].TryGetValue(langCols[c], out var lst))
                            sheet.Cell(r + 2, c + 2).Value = string.Join(" | ", lst);
                    }
                }
                sheet.Columns().AdjustToContents();
                wb.SaveAs(outputPath);
            }

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    termbasePath = tbPath,
                    outputPath,
                    entryCount = rows.Count,
                    languages = langCols
                }
            };
        }

        // ─── TM 单条 TU 操作 ───────────────────────────────────────

        private static TranslationUnit BuildTu(string srcText, string tgtText,
            CultureCode srcLang, CultureCode tgtLang)
        {
            var src = new Segment(srcLang);
            src.Add(new Sdl.LanguagePlatform.Core.Text(srcText));
            var tgt = new Segment(tgtLang);
            tgt.Add(new Sdl.LanguagePlatform.Core.Text(tgtText));
            return new TranslationUnit(src, tgt);
        }

        /// <summary>
        /// 向 TM 添加一条 TU。
        /// params: tm_path, source_text, target_text, overwrite_existing?
        /// </summary>
        public static CommandResponse AddTu(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var srcText = RequireString(p, "source_text");
            var tgtText = RequireString(p, "target_text");
            var overwrite = GetBool(p, "overwrite_existing", false);
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 不存在: {tmPath}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var dir = (FileBasedTranslationMemoryLanguageDirection)tm.LanguageDirection;
            var tu = BuildTu(srcText, tgtText, dir.SourceLanguage, dir.TargetLanguage);
            tu.ConfirmationLevel = ConfirmationLevel.Translated;

            var importSettings = new ImportSettings
            {
                CheckMatchingSublanguages = false,
                IncrementUsageCount = false,
                ExistingTUsUpdateMode = overwrite
                    ? ImportSettings.TUUpdateMode.Overwrite
                    : ImportSettings.TUUpdateMode.LeaveUnchanged,
            };

            var importResult = dir.AddTranslationUnit(tu, importSettings);
            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    action = importResult?.Action.ToString(),
                    error = importResult?.ErrorCode.ToString(),
                    resourceId = tu.ResourceId?.Id.ToString()
                }
            };
        }

        private static TranslationUnit FindTuByResourceId(
            FileBasedTranslationMemoryLanguageDirection dir, int resId, int batchSize = 500)
        {
            var iter = new RegularIterator(batchSize);
            TranslationUnit[] tus;
            while ((tus = dir.GetTranslationUnits(ref iter)) != null && tus.Length > 0)
            {
                foreach (var tu in tus)
                {
                    if (tu.ResourceId != null && tu.ResourceId.Id == resId)
                        return tu;
                }
            }
            return null;
        }

        /// <summary>
        /// 按 ResourceId 更新 TM 中已存在的 TU 的源/译文。
        /// params: tm_path, resource_id (int), source_text?, target_text?
        /// </summary>
        public static CommandResponse UpdateTu(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var resourceIdStr = RequireString(p, "resource_id");
            var newSrc = GetString(p, "source_text");
            var newTgt = GetString(p, "target_text");
            if (string.IsNullOrEmpty(newSrc) && string.IsNullOrEmpty(newTgt))
                throw new ArgumentException("至少需要 source_text 或 target_text 之一");
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 不存在: {tmPath}");
            if (!int.TryParse(resourceIdStr, out int resId))
                throw new ArgumentException($"resource_id 必须是整数: {resourceIdStr}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var dir = (FileBasedTranslationMemoryLanguageDirection)tm.LanguageDirection;
            var tu = FindTuByResourceId(dir, resId);
            if (tu == null)
                throw new InvalidOperationException($"未找到 ResourceId={resId} 的 TU");

            if (!string.IsNullOrEmpty(newSrc))
            {
                var s = new Segment(dir.SourceLanguage);
                s.Add(new Sdl.LanguagePlatform.Core.Text(newSrc));
                tu.SourceSegment = s;
            }
            if (!string.IsNullOrEmpty(newTgt))
            {
                var s = new Segment(dir.TargetLanguage);
                s.Add(new Sdl.LanguagePlatform.Core.Text(newTgt));
                tu.TargetSegment = s;
            }

            dir.UpdateTranslationUnit(tu);
            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    resourceId = resId,
                    newSource = tu.SourceSegment?.ToPlain(),
                    newTarget = tu.TargetSegment?.ToPlain()
                }
            };
        }

        /// <summary>
        /// 按 ResourceId 删除 TM 中的 TU。
        /// params: tm_path, resource_id (int)
        /// </summary>
        public static CommandResponse DeleteTu(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var resourceIdStr = RequireString(p, "resource_id");
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 不存在: {tmPath}");
            if (!int.TryParse(resourceIdStr, out int resId))
                throw new ArgumentException($"resource_id 必须是整数: {resourceIdStr}");

            var tm = new FileBasedTranslationMemory(tmPath);
            var dir = (FileBasedTranslationMemoryLanguageDirection)tm.LanguageDirection;
            var tu = FindTuByResourceId(dir, resId);
            if (tu == null)
                throw new InvalidOperationException($"未找到 ResourceId={resId} 的 TU");

            dir.DeleteTranslationUnit(tu.ResourceId);
            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new { tmPath, resourceId = resId, deleted = true }
            };
        }

        // ─── 文档对齐 ──────────────────────────────────────────────

        /// <summary>
        /// 把原文/译文对齐结果作为 TU 批量写入目标 TM。
        /// 输入两种方式（任选其一）:
        /// (1) pairs: list of {source, target}
        /// (2) source_file + target_file: 两个 .txt 文件，按行 1:1 对齐
        /// params: tm_path, pairs? | source_file?, target_file?, batch_size?
        /// </summary>
        public static CommandResponse Alignment(JsonElement p)
        {
            var tmPath = RequireString(p, "tm_path");
            var batchSize = GetInt(p, "batch_size", 100);
            if (!File.Exists(tmPath))
                throw new FileNotFoundException($"TM 不存在: {tmPath}");

            var pairs = new List<(string src, string tgt)>();

            if (p.TryGetProperty("pairs", out var pairsProp) && pairsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pairsProp.EnumerateArray())
                {
                    var s = item.TryGetProperty("source", out var sp) ? sp.GetString() : null;
                    var t = item.TryGetProperty("target", out var tp) ? tp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(s) && !string.IsNullOrWhiteSpace(t))
                        pairs.Add((s, t));
                }
            }
            else
            {
                var srcFile = GetString(p, "source_file");
                var tgtFile = GetString(p, "target_file");
                if (string.IsNullOrEmpty(srcFile) || string.IsNullOrEmpty(tgtFile))
                    throw new ArgumentException("需要提供 pairs 或 source_file+target_file");
                if (!File.Exists(srcFile))
                    throw new FileNotFoundException($"源文件不存在: {srcFile}");
                if (!File.Exists(tgtFile))
                    throw new FileNotFoundException($"目标文件不存在: {tgtFile}");

                var srcLines = File.ReadAllLines(srcFile);
                var tgtLines = File.ReadAllLines(tgtFile);
                int n = Math.Min(srcLines.Length, tgtLines.Length);
                for (int i = 0; i < n; i++)
                {
                    var s = srcLines[i].Trim();
                    var t = tgtLines[i].Trim();
                    if (s.Length > 0 && t.Length > 0)
                        pairs.Add((s, t));
                }
            }

            if (pairs.Count == 0)
                throw new InvalidOperationException("未读取到任何对齐对");

            var tm = new FileBasedTranslationMemory(tmPath);
            var dir = (FileBasedTranslationMemoryLanguageDirection)tm.LanguageDirection;
            var importSettings = new ImportSettings
            {
                CheckMatchingSublanguages = false,
                IncrementUsageCount = false,
                ExistingTUsUpdateMode = ImportSettings.TUUpdateMode.LeaveUnchanged,
            };

            int added = 0;
            var batch = new List<TranslationUnit>(batchSize);
            foreach (var (src, tgt) in pairs)
            {
                var tu = BuildTu(src, tgt, dir.SourceLanguage, dir.TargetLanguage);
                tu.ConfirmationLevel = ConfirmationLevel.Translated;
                tu.Origin = TranslationUnitOrigin.Alignment;
                batch.Add(tu);
                if (batch.Count >= batchSize)
                {
                    dir.AddTranslationUnits(batch.ToArray(), importSettings);
                    added += batch.Count;
                    batch.Clear();
                }
            }
            if (batch.Count > 0)
            {
                dir.AddTranslationUnits(batch.ToArray(), importSettings);
                added += batch.Count;
            }

            tm.Save();

            return new CommandResponse
            {
                Success = true,
                Data = new
                {
                    tmPath,
                    pairCount = pairs.Count,
                    added
                }
            };
        }
    }
}
