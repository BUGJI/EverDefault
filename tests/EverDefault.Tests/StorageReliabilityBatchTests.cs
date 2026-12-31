using System;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class StorageReliabilityBatchTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ed-batch-" + Guid.NewGuid().ToString("N"));
        private readonly NameSpaceRule _rule = new NameSpaceRule { Id = Guid.NewGuid(), Name = "original" };
        private readonly JsonRuleStore _rules;
        private readonly JsonBaselineStore _baselines;
        private string RulesPath => Path.Combine(_root, "rules.json");
        private string BaselinePath => Path.Combine(_root, "baseline.json");

        public StorageReliabilityBatchTests()
        {
            Directory.CreateDirectory(_root);
            _rules = new JsonRuleStore(RulesPath);
            _baselines = new JsonBaselineStore(BaselinePath);
            _rules.Upsert(_rule);
        }

        public void Dispose() => Directory.Delete(_root, true);

        [Fact]
        public void InvalidBaselineBlocksRuleDeletionBeforeAnyWrites()
        {
            File.WriteAllText(BaselinePath, "[null]");
            var bytes = File.ReadAllBytes(RulesPath);
            Assert.Throws<InvalidDataException>(() => Delete());
            Assert.Equal(bytes, File.ReadAllBytes(RulesPath));
            Assert.Equal("[null]", File.ReadAllText(BaselinePath));
        }

        private void Delete()
        {
            RuleStoreBatch.Commit(_rules, _baselines,
                () => _rules.Delete(_rule.Id), () => _baselines.DeleteForRule(_rule.Id));
        }

        [Fact]
        public void FailedSecondWriteRestoresRulesAndCanRetry()
        {
            _baselines.ReplaceForRule(_rule.Id, new[] { new BaselineRecord { Data = "old" } });
            using (File.Open(BaselinePath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() => Delete());

            Assert.Equal(_rule.Name, new JsonRuleStore(RulesPath).Get(_rule.Id).Name);
            Assert.Equal("old", Assert.Single(_baselines.GetForRule(_rule.Id)).Data);
            Delete();
            Assert.Empty(new JsonRuleStore(RulesPath).GetAll());
            Assert.Empty(new JsonBaselineStore(BaselinePath).GetForRule(_rule.Id));
        }

        [Fact]
        public void InterruptedBatchDiscardsPartialBaselineAndRule()
        {
            var added = new NameSpaceRule { Id = Guid.NewGuid(), Name = "never committed" };
            Assert.Throws<InvalidOperationException>(() =>
                RuleStoreBatch.Commit(_rules, _baselines, () => _rules.Upsert(added), () =>
                {
                    _baselines.ReplaceForRule(added.Id, new[] { new BaselineRecord { Data = "partial" } });
                    throw new InvalidOperationException();
                }));
            Assert.Null(new JsonRuleStore(RulesPath).Get(added.Id));
            Assert.Empty(_baselines.GetForRule(added.Id));
            Assert.False(File.Exists(BaselinePath));
        }

        [Fact]
        public void NearOverflowLogStillAllowsRepeatedAppend()
        {
            var path = Path.Combine(_root, "logs.jsonl");
            File.WriteAllText(path, "{\"Id\":9223372036854775806}\n");
            var logs = new JsonChangeLogStore(path);
            try
            {
                logs.Append(new ChangeLogEntry());
                logs.Append(new ChangeLogEntry());
            }
            finally { logs.Flush(); }
            Assert.Equal(3L, new JsonChangeLogStore(path).LastId);
        }
    }
}
