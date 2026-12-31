using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EverDefault.App.Services
{
    /// <summary>Only portable v1 documents belong here. Never interpret a runtime type name.</summary>
    internal static class RuleBackupFile
    {
        internal const int MaxBytes = 16 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(true, true);

        public static void Write(string path, IList<RuleBase> rules, bool overwrite)
        {
            if (rules == null || rules.Count == 0 || rules.Any(r => r == null))
                throw new InvalidDataException("保护列表为空或不完整。");
            var bytes = Utf8.GetBytes(PipeJson.Serialize(RuleDocumentMapper.ToDocument(rules)));
            if (bytes.Length > MaxBytes)
                throw new InvalidDataException("导出内容超过 16 MiB，无法作为单份备份导入。");

            // A failed export must leave the user's previous backup intact.
            var destination = Path.GetFullPath(path);
            var temp = Path.Combine(Path.GetDirectoryName(destination),
                ".everdefault-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                // Older services accepted values that the portable reader rejects.
                // Check the exact file before replacing a known-good backup.
                try { Read(temp); }
                catch (Exception ex) when (ex is InvalidDataException || ex is JsonException)
                {
                    throw new InvalidDataException("备份无法通过还原检查，目标文件未更改。\n" + ex.Message, ex);
                }
                if (overwrite)
                    File.Replace(temp, destination, null);
                else
                    File.Move(temp, destination);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        public static List<RuleBase> Read(string path)
        {
            using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length > MaxBytes)
                    throw new InvalidDataException("备份超过 16 MiB，请选择较小的规则文件。");
                using (var text = new StreamReader(input, Utf8, true))
                using (var json = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 32 })
                {
                    var document = JObject.Load(json, new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                    });
                    if (json.Read())
                        throw new InvalidDataException("规则文档后还有其他内容。");
                    CheckNames(document);
                    var version = document.GetValue("Version", StringComparison.OrdinalIgnoreCase);
                    if (version != null && (version.Type != JTokenType.Integer || version.ToString() != "1"))
                        throw new InvalidDataException("仅支持版本 1 的规则备份。");
                    var rows = document.GetValue("Rules", StringComparison.OrdinalIgnoreCase) as JArray;
                    if (rows == null)
                        throw new InvalidDataException("找不到 Rules 数组，请选择导出的规则备份。");

                    var rules = new List<RuleBase>(rows.Count);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        try { rules.Add(ParseRule(rows[i] as JObject)); }
                        catch (Exception ex) when (ex is JsonException || ex is InvalidDataException ||
                                                   ex is FormatException || ex is OverflowException)
                        {
                            throw new InvalidDataException("第 " + (i + 1) + " 条规则无效，无法读取整份备份。\n" + ex.Message, ex);
                        }
                    }
                    return rules;
                }
            }
        }

        private static void CheckNames(JObject obj)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in obj.Properties())
                if (!names.Add(field.Name) || field.Name.StartsWith("$", StringComparison.Ordinal))
                    throw new InvalidDataException("存在重复字段或不支持的元数据。");
        }

        private static RuleBase ParseRule(JObject row)
        {
            if (row == null)
                throw new InvalidDataException("规则必须是对象。");
            CheckNames(row);
            foreach (var field in new[] { "Enabled", "ManageOpenWith", "ManageFileAssociation", "RefreshShell" })
            {
                var value = row.GetValue(field, StringComparison.OrdinalIgnoreCase);
                if (value != null && value.Type != JTokenType.Boolean &&
                    !(value.Type == JTokenType.Null && field != "Enabled"))
                    throw new InvalidDataException(field + " 必须为 true 或 false。");
            }
            foreach (var field in new[] { "IntervalSeconds", "Priority" })
            {
                var value = row.GetValue(field, StringComparison.OrdinalIgnoreCase);
                if (value != null && value.Type != JTokenType.Integer)
                    throw new InvalidDataException(field + " 必须是整数。");
            }
            var map = row.GetValue("ProgIdMap", StringComparison.OrdinalIgnoreCase) as JObject;
            if (map != null)
            {
                CheckNames(map);
                var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in map.Properties())
                {
                    var extension = DefaultAppRule.NormalizeExtension(pair.Name);
                    if (extension == null || !extensions.Add(extension))
                        throw new InvalidDataException("ProgIdMap 含空白或规范化后重复的扩展名。");
                }
            }

            var dto = row.ToObject<RuleDto>();
            ValidateEnum<RuleModule>(dto.Kind, "Kind");
            ValidateEnum<RuleAction>(dto.Action, "Action");
            ValidateEnum<RuleMode>(dto.Mode, "Mode");
            ValidateEnum<OsFamily>(dto.MinOs, "MinOs");
            ValidateEnum<OsFamily>(dto.MaxOs, "MaxOs");
            if (dto.OnMismatch != null) ValidateEnum<RuleAction>(dto.OnMismatch, "OnMismatch");
            if (dto.ValueMatchType != null) ValidateEnum<ValueMatchType>(dto.ValueMatchType, "ValueMatchType");
            if (dto.NameSpaceMatchType != null) ValidateEnum<NameSpaceMatchType>(dto.NameSpaceMatchType, "NameSpaceMatchType");
            if (dto.DeleteScope != null) ValidateEnum<NameSpaceDeleteScope>(dto.DeleteScope, "DeleteScope");

            string error;
            var rule = RuleDocumentMapper.ToRule(dto, out error);
            if (rule == null) throw new InvalidDataException(error);
            if (rule.MinOs > rule.MaxOs)
                throw new InvalidDataException("最低系统版本不能高于最高版本。");
            if (rule.Mode == RuleMode.Schedule && dto.IntervalSeconds <= 0)
                throw new InvalidDataException("定时检查需要正整数秒数。");
            if (rule is CustomRegistryRule &&
                (dto.KeyPatterns == null || dto.KeyPatterns.Count == 0 || dto.KeyPatterns.Any(string.IsNullOrWhiteSpace)))
                throw new InvalidDataException("缺少自定义规则的注册表键。");
            return rule;
        }

        private static void ValidateEnum<T>(string value, string field) where T : struct
        {
            T parsed;
            // Enum.TryParse accepts unknown integers and combines comma-separated values.
            if (value == null || value.Contains(",") || !Enum.TryParse(value, true, out parsed) ||
                !Enum.IsDefined(typeof(T), parsed))
                throw new InvalidDataException("不支持的 " + field + "，请检查备份。");
        }
    }
}
