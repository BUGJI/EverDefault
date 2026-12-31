using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using Newtonsoft.Json;

namespace EverDefault.App.Services
{
    /// <summary>
    /// Json.NET normally converts a string such as "true" before assigning a bool.
    /// Check the original tokens and property names before the DTO reader sees them.
    /// No JObject, JArray or second pass over an individual rule is needed.
    /// </summary>
    internal sealed class RuleBackupReader : JsonReader
    {
        private const int DepthLimit = 32;
        private static readonly JsonNameTable KnownNames = CreateNameTable();
        private readonly JsonTextReader _input;
        private readonly HashSet<string>[] _fields = new HashSet<string>[DepthLimit + 1];
        private readonly HashSet<string> _rootNames = new HashSet<string>(StringComparer.Ordinal);
        private string _ruleField;
        private bool _inMap;

        internal bool InRules { get; set; }

        internal RuleBackupReader(JsonTextReader input)
        {
            _input = input;
            _input.MaxDepth = MaxDepth = DepthLimit;
            _input.DateParseHandling = DateParseHandling = DateParseHandling.None;
            _input.PropertyNameTable = KnownNames;
        }

        private static JsonNameTable CreateNameTable()
        {
            // Intern only the finite schema, never names supplied by an import.
            var table = new DefaultJsonNameTable();
            foreach (var property in typeof(RuleDto).GetProperties()) table.Add(property.Name);
            return table;
        }

        internal JsonToken Next()
        {
            while (Read())
                if (TokenType != JsonToken.Comment) return TokenType;
            throw new JsonReaderException("规则文档意外结束。");
        }

        public override bool Read()
        {
            if (!_input.Read()) return false;
            var token = _input.TokenType;
            var depth = _input.Depth;
            if (_ruleField != null && token != JsonToken.Comment)
            {
                CheckValue(_ruleField, token);
                _inMap = token == JsonToken.StartObject &&
                         string.Equals(_ruleField, nameof(RuleDto.ProgIdMap), StringComparison.OrdinalIgnoreCase);
                _ruleField = null;
            }

            // Root object is at depth 0, the Rules array at 1, each rule at 2 and
            // its optional ProgIdMap at 3. Still check duplicate keys in skipped data.
            if (token == JsonToken.StartObject)
            {
                var known = depth == 0 || (InRules && depth == 2) || (_inMap && depth == 3);
                var comparer = known ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (_fields[depth] == null || _fields[depth].Comparer != comparer)
                    _fields[depth] = new HashSet<string>(comparer);
            }
            else if (token == JsonToken.EndObject)
            {
                // Reuse the small rule field set without retaining an unusually large map.
                if (_fields[depth].Count > 64) _fields[depth] = null;
                else _fields[depth].Clear();
                if (depth == 3) _inMap = false;
            }
            else if (token == JsonToken.PropertyName)
            {
                var name = (string)_input.Value;
                if (depth == 1 && !_rootNames.Add(name))
                    throw new JsonReaderException("规则文档包含重复字段。");
                var mapKey = depth == 4 && _inMap;
                // Keep v1's name checks on the root, rules and ProgIdMap. Unknown
                // extension values are skipped without interpreting their metadata.
                if ((depth == 1 || (InRules && depth == 3) || mapKey) && name.StartsWith("$", StringComparison.Ordinal))
                    throw new InvalidDataException("存在不支持的元数据。");
                var key = mapKey ? DefaultAppRule.NormalizeExtension(name) : name;
                if (key == null || !_fields[depth - 1].Add(key))
                    throw new InvalidDataException(mapKey
                        ? "ProgIdMap 含空白或规范化后重复的扩展名。" : "存在重复字段。");
                if (InRules && depth == 3) _ruleField = name;
            }

            SetToken(token, _input.Value);
            return true;
        }

        private static void CheckValue(string name, JsonToken token)
        {
            if (name.Equals(nameof(RuleDto.Enabled), StringComparison.OrdinalIgnoreCase)
                || name.Equals(nameof(RuleDto.ManageOpenWith), StringComparison.OrdinalIgnoreCase)
                || name.Equals(nameof(RuleDto.ManageFileAssociation), StringComparison.OrdinalIgnoreCase)
                || name.Equals(nameof(RuleDto.RefreshShell), StringComparison.OrdinalIgnoreCase))
            {
                if (token != JsonToken.Boolean && !(token == JsonToken.Null &&
                    !name.Equals(nameof(RuleDto.Enabled), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(name + " 必须为 true 或 false。");
            }
            else if ((name.Equals(nameof(RuleDto.IntervalSeconds), StringComparison.OrdinalIgnoreCase)
                || name.Equals(nameof(RuleDto.Priority), StringComparison.OrdinalIgnoreCase))
                && token != JsonToken.Integer)
                throw new InvalidDataException(name + " 必须是整数。");
        }
    }
}
