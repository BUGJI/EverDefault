using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using Newtonsoft.Json;

namespace EverDefault.App.Services
{
    /// <summary>Only portable v1 documents belong here. Never interpret a runtime type name.</summary>
    internal static class RuleBackupFile
    {
        internal const int MaxBytes = 16 * 1024 * 1024;
        private const int BufferSize = 16 * 1024;
        private static readonly Encoding ReadUtf8 = new UTF8Encoding(true, true);
        private static readonly Encoding WriteUtf8 = new UTF8Encoding(false, true);

        public static void Write(string path, IList<RuleBase> rules, bool overwrite)
        {
            if (rules == null || rules.Count == 0 || rules.Any(r => r == null))
                throw new InvalidDataException("保护列表为空或不完整。");

            var destination = Path.GetFullPath(path);
            var temp = Path.Combine(Path.GetDirectoryName(destination),
                ".everdefault-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new BackupOutput(temp))
                {
                    created = true;
                    using (var text = new StreamWriter(stream, WriteUtf8, BufferSize, true))
                    using (var json = new JsonTextWriter(text) { AutoCompleteOnClose = false })
                    {
                        var serializer = new JsonSerializer { NullValueHandling = NullValueHandling.Ignore };
                        json.WriteStartObject();
                        json.WritePropertyName(nameof(RuleDocument.Version));
                        json.WriteValue(1);
                        json.WritePropertyName(nameof(RuleDocument.ExportedUtc));
                        json.WriteValue(DateTime.UtcNow);
                        json.WritePropertyName(nameof(RuleDocument.Rules));
                        json.WriteStartArray();
                        foreach (var rule in rules)
                            serializer.Serialize(json, RuleDocumentMapper.ToDto(rule));
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }
                    stream.Flush(true);
                }

                // Check the exact file before publishing it. Reuse the full import path,
                // but discard each reconstructed rule instead of retaining a second list.
                try
                {
                    if (ReadDocument(temp, null) != rules.Count)
                        throw new InvalidDataException("导出规则数量不一致。");
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is JsonException)
                {
                    throw new InvalidDataException("备份无法通过还原检查，目标文件未更改。\n" + ex.Message, ex);
                }
                if (overwrite) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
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

        // Check actual UTF-8 bytes before each buffered write, including escape sequences.
        private sealed class BackupOutput : FileStream
        {
            internal BackupOutput(string path)
                : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) { }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Position > MaxBytes - count)
                    throw new InvalidDataException("导出内容超过 16 MiB，无法作为单份备份导入。");
                base.Write(buffer, offset, count);
            }
        }

        public static List<RuleBase> Read(string path)
        {
            var rules = new List<RuleBase>();
            ReadDocument(path, rules);
            return rules;
        }

        private static int ReadDocument(string path, List<RuleBase> rules)
        {
            using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length > MaxBytes)
                    throw new InvalidDataException("备份超过 16 MiB，请选择较小的规则文件。");
                using (var text = new StreamReader(input, ReadUtf8, true, BufferSize))
                using (var source = new JsonTextReader(text))
                using (var json = new RuleBackupReader(source))
                {
                    if (json.Next() != JsonToken.StartObject)
                        throw new InvalidDataException("规则文档必须是对象。");
                    int count = -1;
                    while (json.Next() != JsonToken.EndObject)
                    {
                        if (json.TokenType != JsonToken.PropertyName)
                            throw new InvalidDataException("规则文档字段无效。");
                        var name = (string)json.Value;
                        var token = json.Next();
                        if (name.Equals(nameof(RuleDocument.Version), StringComparison.OrdinalIgnoreCase))
                        {
                            if (token != JsonToken.Integer || !(json.Value is long version) || version != 1)
                                throw new InvalidDataException("仅支持版本 1 的规则备份。");
                        }
                        else if (name.Equals(nameof(RuleDocument.Rules), StringComparison.OrdinalIgnoreCase))
                        {
                            if (token != JsonToken.StartArray)
                                throw new InvalidDataException("Rules 必须是数组。");
                            count = ReadRows(json, rules);
                        }
                        else json.Skip();
                    }
                    if (json.Read())
                        throw new InvalidDataException("规则文档后还有其他内容。");
                    if (count < 0)
                        throw new InvalidDataException("找不到 Rules 数组，请选择导出的规则备份。");
                    return count;
                }
            }
        }

        private static int ReadRows(RuleBackupReader json, List<RuleBase> rules)
        {
            var serializer = new JsonSerializer
            {
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                DateParseHandling = DateParseHandling.None,
                TypeNameHandling = TypeNameHandling.None
            };
            json.InRules = true;
            int count = 0;
            while (true)
            {
                try
                {
                    if (json.Next() == JsonToken.EndArray) break;
                    if (json.TokenType != JsonToken.StartObject)
                        throw new InvalidDataException("规则必须是对象。");
                    var rule = ParseRule(serializer.Deserialize<RuleDto>(json));
                    rules?.Add(rule);
                    count++;
                }
                catch (Exception ex) when (ex is JsonException || ex is InvalidDataException ||
                                           ex is FormatException || ex is OverflowException)
                {
                    throw new InvalidDataException("第 " + (count + 1) + " 条规则无效，无法读取整份备份。\n" + ex.Message, ex);
                }
            }
            json.InRules = false;
            return count;
        }

        private static RuleBase ParseRule(RuleDto dto)
        {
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
            // Standard exports use names. The mapper will parse them while setting
            // the rule properties, so don't also run Enum.TryParse on every name here.
            if (value != null && EnumNames<T>.Known.Contains(value)) return;
            T parsed;
            // Enum.TryParse accepts unknown integers and combines comma-separated values.
            if (value == null || value.Contains(",") || !Enum.TryParse(value, true, out parsed) ||
                !Enum.IsDefined(typeof(T), parsed))
                throw new InvalidDataException("不支持的 " + field + "，请检查备份。");
        }

        private static class EnumNames<T> where T : struct
        {
            public static readonly HashSet<string> Known =
                new HashSet<string>(Enum.GetNames(typeof(T)), StringComparer.OrdinalIgnoreCase);
        }
    }
}
