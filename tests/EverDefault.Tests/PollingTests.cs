using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public class PollingTests
    {
        private readonly ServiceStatus _status = new ServiceStatus
        {
            Running = true, StartedUtc = new DateTime(2025, 3, 4, 0, 0, 0, DateTimeKind.Utc), RulesRevision = 1
        };
        private readonly NameSpaceRule _rule = new NameSpaceRule { Id = Guid.NewGuid(), Name = "first" };
        private readonly List<long?> _queries = new List<long?>();
        private readonly StatusPollingService _poll;
        private int _reads;
        private bool _rulesOffline;
        private int _wireRevision;
        private DateTime _wireStartedUtc;
        private Func<long?, IpcResponse> _page;

        public PollingTests()
        {
            _poll = new StatusPollingService(Send);
            _page = after => Page();
        }

        private IpcResponse Send(string command, object request)
        {
            switch (command)
            {
                case IpcProtocol.CommandGetStatus:
                    return IpcResponse.Ok(PipeJson.Serialize(_status));
                case IpcProtocol.CommandGetRules:
                    Assert.True(Assert.IsType<RuleListQuery>(request).PreviewConflicts);
                    _reads++;
                    if (_rulesOffline) return IpcResponse.Fail("offline");
                    return IpcResponse.Ok(RuleCodec.SerializeObject(new RuleListResult
                    {
                        Rules = { _rule }, RulesRevision = _wireRevision, StartedUtc = _wireStartedUtc
                    }));
                case IpcProtocol.CommandGetLog:
                    var query = (LogQuery)request;
                    Assert.Equal(500, query.Max);
                    _queries.Add(query.AfterId);
                    return _page(query.AfterId);
                default:
                    throw new InvalidOperationException(command);
            }
        }

        private IpcResponse Page(params long[] ids)
        {
            return IpcResponse.Ok(PipeJson.Serialize(new LogPage
            {
                Entries = ids.Select(id => new ChangeLogEntry
                {
                    Id = id, RuleId = _rule.Id, Utc = _status.StartedUtc
                }).ToList(),
                LastId = _status.LogLastId
            }));
        }

        private RefreshSnapshot Initial(long id = 1)
        {
            _status.LogLastId = id;
            _page = after => Page(id);
            return _poll.Fetch();
        }

        [Fact]
        public void MismatchedRuleResponsesAreNeverCachedAsCurrent()
        {
            Initial();
            _status.RulesRevision++;
            _wireRevision = _status.RulesRevision - 1;
            Assert.True(_poll.Fetch().RulesUnavailable);
            _wireRevision = _status.RulesRevision;
            _wireStartedUtc = _status.StartedUtc.AddHours(1);
            Assert.True(_poll.Fetch().RulesUnavailable);
            _wireStartedUtc = _status.StartedUtc;
            _rule.Name = "current";
            var current = _poll.Fetch();
            Assert.True(current.ServiceRunning);
            Assert.Equal("current", current.Rules.Single().Rule.Name);
            Assert.Equal(4, _reads);
        }

        [Fact]
        public void RetentionRefreshesRowsWithUnchangedLastIdWithoutReplayingAlerts()
        {
            _status.LogLastId = 3;
            _page = after => Page(3, 2, 1);
            var first = _poll.Fetch();
            Assert.Equal(3, first.Logs.Count);
            _status.LogRetentionRevision++;
            _page = after => Page(3);
            var current = _poll.Fetch();
            Assert.True(current.LogsChanged);
            Assert.False(current.LogReset);
            Assert.Equal(3L, Assert.Single(current.Logs).Id);
            Assert.Equal(new long?[] { null, null }, _queries);
            Assert.False(_poll.Fetch().LogsChanged);
        }

        [Fact]
        public void UnavailableRetentionRefreshCannotExposeRemovedRows()
        {
            Initial();
            _status.LogRetentionRevision++;
            _page = after => IpcResponse.Fail("offline");
            var offline = _poll.Fetch();
            Assert.True(offline.LogUnavailable);
            Assert.Empty(offline.Logs);
            _page = after => Page(1);
            Assert.Single(_poll.Fetch().Logs);
        }

        [Fact]
        public void IncompleteFullPageDoesNotReplaceGoodRows()
        {
            var first = Initial();
            _status.LogLastId = 501;
            _page = after => IpcResponse.Ok("{}");
            var offline = _poll.Fetch();
            Assert.True(offline.LogUnavailable);
            Assert.Same(first.Logs, offline.Logs);
            _page = after => Page(501, 500);
            Assert.Equal(501L, _poll.Fetch().Logs.First().Id);
        }

        [Fact]
        public void SameRevisionAfterRestartRetriesFailedRules()
        {
            Initial();
            _status.StartedUtc = _status.StartedUtc.AddHours(1);
            _rule.Name = "second";
            _rulesOffline = true;
            var failure = _poll.Fetch();
            _rulesOffline = false;
            var next = _poll.Fetch();
            Assert.Equal("second", next.Rules.Single().Rule.Name);
            Assert.Equal("second", next.Logs.Single().RuleName);
            Assert.Equal(3, _reads);
            Assert.Null(failure.Rules);
            Assert.True(failure.RulesUnavailable);
            Assert.True(next.NewSession);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("{")]
        [InlineData("{}")]
        public void IncompleteStatusNeverEnablesActions(string payload)
        {
            var result = new StatusPollingService((cmd, req) => IpcResponse.Ok(payload)).Fetch();
            Assert.False(result.ServiceRunning);
            Assert.Null(result.Rules);
            Assert.NotNull(result.StatusError);
        }

        [Fact]
        public void NoChangesReuseBothSnapshots()
        {
            var first = Initial();
            var second = _poll.Fetch();
            Assert.Single(_queries);
            Assert.Equal(1, _reads);
            Assert.Same(first.Rules, second.Rules);
            Assert.Same(first.Logs, second.Logs);
            Assert.False(second.NewSession || second.LogsChanged || second.RulesChanged);
        }

        [Fact]
        public void IncrementKeepsPublishedSnapshotIntact()
        {
            var first = Initial();
            _status.LogLastId = 3;
            _page = after => Page(2, 3);
            var next = _poll.Fetch();
            Assert.Equal(new long[] { 3, 2, 1 }, next.Logs.Select(i => i.Id));
            Assert.Equal(new long?[] { null, 1 }, _queries);
            Assert.Same(first.Logs.Single(), next.Logs.Last());
            Assert.Equal(_status.StartedUtc, next.Logs.First().Utc);
        }

        [Theory]
        [InlineData(new long[] { 2, 4 })]
        [InlineData(new long[] { 2, 2, 3, 4 })]
        [InlineData(new long[] { 2, 3 })]
        [InlineData(new long[] { })]
        public void DiscontinuousDeltasFetchNewestPage(long[] delta)
        {
            Initial();
            _status.LogLastId = 4;
            _page = after => after.HasValue ? Page(delta) : Page(4, 3, 2);
            var next = _poll.Fetch();
            Assert.Equal(new long[] { 4, 3, 2 }, next.Logs.Select(i => i.Id));
            Assert.Equal(new long?[] { null, 1, null }, _queries);
        }

        [Fact]
        public void LargeBurstUsesOneLatestPage()
        {
            Initial();
            _status.LogLastId = 1500;
            _page = after => Page(Enumerable.Range(1001, 500).Select(i => (long)i).Reverse().ToArray());
            var next = _poll.Fetch();
            Assert.Equal(new long?[] { null, null }, _queries);
            Assert.Equal(500, next.Logs.Count);
            Assert.Equal(1500, next.Logs.First().Id);
            Assert.Equal(1001, next.Logs.Last().Id);
        }

        [Fact]
        public void PartialPageEvictsOnlyOldestRows()
        {
            _status.LogLastId = 500;
            _page = after => Page(Enumerable.Range(1, 500).Select(i => (long)i).Reverse().ToArray());
            var first = _poll.Fetch();
            _status.LogLastId = 502;
            _page = after => Page(501, 502);
            var next = _poll.Fetch();
            Assert.Equal(500, next.Logs.Count);
            Assert.Same(first.Logs[497], next.Logs.Last());
            Assert.Equal(1, first.Logs.Last().Id);
        }

        [Fact]
        public void FailedFullReadOnNewSessionDoesNotLeakOldLogs()
        {
            Initial();
            _status.StartedUtc = _status.StartedUtc.AddMinutes(1);
            _page = after => IpcResponse.Fail("offline");
            var failed = _poll.Fetch();
            Assert.Null(failed.Logs);
            Assert.True(failed.LogUnavailable);
            _page = after => Page(1);
            var next = _poll.Fetch();
            Assert.Single(next.Logs);
            Assert.True(next.LogsChanged);
        }

        [Fact]
        public void BrokenResponsePreservesLastGoodPageAndCursor()
        {
            var first = Initial();
            _status.LogLastId++;
            _page = after => IpcResponse.Ok("{");
            var failed = _poll.Fetch();
            Assert.Same(first.Logs, failed.Logs);
            Assert.True(failed.LogUnavailable);
            _page = after => Page(2);
            Assert.Equal(2, _poll.Fetch().Logs.Count);
            Assert.Equal(1L, _queries.Last());
        }

        [Fact]
        public void ClearFollowedByReusedIdInvalidatesOldContents()
        {
            Initial();
            _status.LogGeneration++;
            _page = after => IpcResponse.Ok(PipeJson.Serialize(new LogPage
            {
                LastId = 1,
                Entries = { new ChangeLogEntry { Id = 1, Result = "failed" } }
            }));
            var next = _poll.Fetch();
            Assert.True(next.LogReset);
            Assert.True(Assert.Single(next.Logs).IsFailed);
            Assert.Equal(new long?[] { null, null }, _queries);
            Assert.False(_poll.Fetch().LogReset);
        }

        [Fact]
        public void ClearResetsLogWithoutDiscardingValidRules()
        {
            var first = Initial(10);
            _status.LogLastId = 0;
            _page = after => Page();
            var next = _poll.Fetch();
            Assert.Same(first.Rules, next.Rules);
            Assert.Empty(next.Logs);
            Assert.Null(_queries.Last());
        }

        [Fact]
        public void RenamedRuleRefreshesCachedLogWithoutAnotherLogRead()
        {
            var first = Initial();
            _status.RulesRevision++;
            _rule.Name = "renamed";
            var second = _poll.Fetch();
            Assert.Equal("renamed", second.Logs.Single().RuleName);
            Assert.Equal("first", first.Logs.Single().RuleName);
            Assert.Single(_queries);
        }

        [Fact]
        public void LegacyServiceStillRefreshesWithoutRevisionSignals()
        {
            _status.RulesRevision = 0;
            _poll.Fetch();
            _poll.Fetch();
            Assert.Equal(2, _reads);
            Assert.Equal(2, _queries.Count);
        }

        [Fact]
        public void PageRestartMarkerIsIndependentOfPollResult()
        {
            var first = Initial();
            var second = _poll.Fetch();
            Assert.True(first.NewSession);
            Assert.False(first.ForPage(false).NewSession);
            Assert.True(second.ForPage(true).NewSession);
            Assert.False(second.NewSession);
        }

        [Fact]
        public void ActivityTiesUseIdAndIgnoreMissingEntries()
        {
            var entries = new[]
            {
                new ChangeLogEntry { Id = 1, Utc = _status.StartedUtc }, null,
                new ChangeLogEntry { Id = 2, Utc = _status.StartedUtc }
            };
            Assert.Equal(new long[] { 2, 1 }, ActivityFactory.Build(entries, null).Select(i => i.Id));
        }
    }
}
