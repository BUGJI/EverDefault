using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using EverDefault.Core.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EverDefault.Ipc
{
    public enum RuleChangeKind { Save = 1, SaveAndRun, Delete, RunSaved, RunSelected, RunAll }

    public sealed class RuleChangeReceipt
    {
        public DateTime StartedUtc { get; set; }
        public int RulesRevision { get; set; }

        [JsonIgnore]
        public bool IsValid => StartedUtc.Kind == DateTimeKind.Utc && StartedUtc != default(DateTime)
                            && RulesRevision > 0;
    }

    public sealed class RuleChangeItem
    {
        public Guid Id { get; set; }
        public bool ExpectMissing { get; set; }
        public string Expected { get; set; }
        public string RuleJson { get; set; }

        [JsonIgnore]
        public RuleBase Value { get; internal set; }
    }

    /// <summary>
    /// Every edited ID has an explicit precondition. A delayed apply is tied to the
    /// engine instance and catalog revision returned by the original save.
    /// </summary>
    public sealed class RuleChange
    {
        public const string ConflictMessage = "规则已发生变化。请刷新并核对最新内容后重试。";

        public RuleChangeKind Kind { get; set; }
        public bool RequireConflict { get; set; }
        public List<RuleChangeItem> Items { get; set; }
        public RuleChangeReceipt Receipt { get; set; }

        // UpdatedUtc alone is insufficient (imports and older clients can retain it).
        // This is a compact equality token, not an authorization credential.
        public static string Fingerprint(RuleBase rule)
        {
            if (rule == null) throw new ArgumentNullException(nameof(rule));
            // JsonRuleStore updates its private copy on commit. The client can make
            // a second edit before polling that timestamp back. Keep CreatedUtc,
            // so replacing a deleted rule with a new rule is still detectable.
            var copy = RuleClone.Clone(rule);
            copy.UpdatedUtc = default(DateTime);
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(RuleCodec.Serialize(copy))));
        }

        public static RuleChange Save(IEnumerable<RuleBase> values, IEnumerable<RuleBase> expected,
            bool run = false, bool requireConflict = false)
        {
            var originals = (expected ?? Enumerable.Empty<RuleBase>()).ToDictionary(r => r.Id);
            var items = new List<RuleChangeItem>();
            foreach (var rule in values)
            {
                RuleBase before;
                bool edit = originals.TryGetValue(rule.Id, out before);
                items.Add(new RuleChangeItem
                {
                    Id = rule.Id,
                    ExpectMissing = !edit,
                    Expected = edit ? Fingerprint(before) : null,
                    RuleJson = RuleCodec.Serialize(rule)
                });
                if (edit) originals.Remove(rule.Id);
            }
            // Editors may split an existing rule into several new ones, but the
            // edited ID must still be present. Never silently turn an edit into an add.
            if (originals.Count != 0) throw new InvalidDataException("编辑目标已改变，请重新选择规则。");
            return new RuleChange
            {
                Kind = run ? RuleChangeKind.SaveAndRun : RuleChangeKind.Save,
                RequireConflict = requireConflict,
                Items = items
            };
        }

        public static RuleChange Delete(IEnumerable<RuleBase> expected) =>
            Existing(RuleChangeKind.Delete, expected);

        public static RuleChange RunSelected(IEnumerable<RuleBase> expected) =>
            Existing(RuleChangeKind.RunSelected, expected);

        private static RuleChange Existing(RuleChangeKind kind, IEnumerable<RuleBase> expected) =>
            new RuleChange
            {
                Kind = kind,
                Items = expected.Select(r => new RuleChangeItem { Id = r.Id, Expected = Fingerprint(r) }).ToList()
            };

        public static RuleChange RunSaved(IEnumerable<Guid> ids, RuleChangeReceipt receipt) =>
            new RuleChange
            {
                Kind = RuleChangeKind.RunSaved,
                Items = ids.Select(id => new RuleChangeItem { Id = id }).ToList(),
                Receipt = receipt
            };

        public static RuleChange RunAll(RuleChangeReceipt receipt) =>
            new RuleChange
            {
                Kind = RuleChangeKind.RunAll,
                Items = new List<RuleChangeItem>(),
                Receipt = receipt
            };

        public static RuleChange Parse(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) throw Invalid();
            var json = JObject.Parse(payload, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            var change = json.ToObject<RuleChange>(JsonSerializer.Create(new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Error
            }));
            if (change == null || !Enum.IsDefined(typeof(RuleChangeKind), change.Kind)
                || change.Items == null || (change.Items.Count == 0) != (change.Kind == RuleChangeKind.RunAll))
                throw Invalid();

            bool save = change.Kind == RuleChangeKind.Save || change.Kind == RuleChangeKind.SaveAndRun;
            bool delayed = change.Kind == RuleChangeKind.RunSaved || change.Kind == RuleChangeKind.RunAll;
            if (delayed ? change.Receipt?.IsValid != true : change.Receipt != null)
                throw Invalid();
            if (change.RequireConflict && (change.Kind != RuleChangeKind.Save || change.Items.Count != 1))
                throw Invalid();

            var ids = new HashSet<Guid>();
            foreach (var item in change.Items)
            {
                if (item == null || item.Id == Guid.Empty || !ids.Add(item.Id)) throw Invalid();
                if (item.ExpectMissing && (!save || change.RequireConflict)) throw Invalid();
                if (item.ExpectMissing || delayed)
                {
                    if (item.Expected != null) throw Invalid();
                }
                else if (item.Expected == null || item.Expected.Length != 44
                    || Convert.FromBase64String(item.Expected).Length != 32) throw Invalid();

                if (!save)
                {
                    if (item.RuleJson != null) throw Invalid();
                    continue;
                }

                // Only the existing whitelist codec may materialize a polymorphic rule.
                item.Value = RuleCodec.Deserialize(item.RuleJson ?? "");
                if (item.Value == null || item.Value.Id != item.Id
                    || (change.RequireConflict && item.Value.Enabled)) throw Invalid();
            }
            return change;
        }

        private static InvalidDataException Invalid() => new InvalidDataException("无效的规则变更请求。");
    }
}
