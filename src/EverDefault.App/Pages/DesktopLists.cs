using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    /// <summary>Keep one WPF view. Publish a changed projection as a single reset.</summary>
    internal sealed class DesktopRows<T> : ObservableCollection<T> where T : class
    {
        private List<T> _published;

        internal bool ReplaceWith(List<T> rows)
        {
            if (ReferenceEquals(_published, rows)) return false;
            if (Count == rows.Count)
            {
                int i = 0;
                while (i < rows.Count && ReferenceEquals(Items[i], rows[i])) i++;
                if (i == rows.Count)
                {
                    _published = rows;
                    return false;
                }
            }

            CheckReentrancy();
            bool resized = Count != rows.Count;
            Items.Clear();
            var storage = Items as List<T>;
            if (storage != null) storage.AddRange(rows);
            else foreach (var row in rows) Items.Add(row);
            _published = rows;
            if (resized) OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return true;
        }
    }

    /// <summary>
    /// Polling publishes immutable lists. A longer query can narrow the last text
    /// matches. A status change only needs to recheck the status filter.
    /// </summary>
    internal abstract class DesktopSearch<T> where T : class
    {
        private List<T> _source;
        private List<T> _matches;
        private List<T> _visible;
        private string _query;
        private string _tag;

        internal List<T> Filter(List<T> source, string query, string tag, bool statusChanged = false)
        {
            query = (query ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(tag)) tag = "all";
            bool changed = !ReferenceEquals(_source, source);
            bool sameQuery = !changed && string.Equals(query, _query, StringComparison.OrdinalIgnoreCase);
            if (sameQuery && !statusChanged && tag == _tag) return _visible;

            if (!sameQuery)
            {
                Prepare(query, changed);
                if (query.Length == 0)
                    _matches = source;
                else
                {
                    var candidates = !changed && query.StartsWith(_query, StringComparison.OrdinalIgnoreCase)
                        ? _matches : source;
                    var matches = new List<T>();
                    foreach (var row in candidates)
                        if (MatchesText(row, query)) matches.Add(row);
                    _matches = matches;
                }
                _source = source;
                _query = query;
            }

            _tag = tag;
            if (tag == "all") return _visible = _matches;
            var result = new List<T>();
            foreach (var row in _matches)
                if (MatchesStatus(row, tag)) result.Add(row);
            return _visible = result;
        }

        protected virtual void Prepare(string query, bool changed) { }
        protected abstract bool MatchesText(T row, string query);
        protected abstract bool MatchesStatus(T row, string tag);
    }

    internal sealed class RuleListSearch : DesktopSearch<RuleRow>
    {
        // Target and Summary are computed properties. Materialize lazily, only
        // for rules whose name and value name didn't already match this query.
        private struct SearchFields
        {
            internal string Target;
            internal string Summary;
            internal string Id;
        }

        private readonly Dictionary<RuleRow, SearchFields> _fields = new Dictionary<RuleRow, SearchFields>();
        private bool _possibleId;

        protected override void Prepare(string query, bool changed)
        {
            if (changed) _fields.Clear();
            _possibleId = query.Length <= 36;
            for (int i = 0; _possibleId && i < query.Length; i++)
                _possibleId = query[i] == '-' || Uri.IsHexDigit(query[i]);
        }

        protected override bool MatchesText(RuleRow row, string query)
        {
            var custom = row.Rule as CustomRegistryRule;
            if (SearchText.Matches(row.Name, query) || SearchText.Matches(custom?.ValueName, query))
                return true;

            SearchFields fields;
            if (!_fields.TryGetValue(row, out fields))
            {
                fields.Target = row.Target;
                fields.Summary = row.Summary;
                _fields.Add(row, fields);
            }
            if (SearchText.Matches(fields.Target, query) || SearchText.Matches(fields.Summary, query))
                return true;
            if (!_possibleId) return false;
            if (fields.Id == null)
            {
                fields.Id = row.Rule.Id.ToString("D");
                _fields[row] = fields;
            }
            return SearchText.Matches(fields.Id, query);
        }

        protected override bool MatchesStatus(RuleRow row, string tag)
        {
            if (tag == "enabled") return row.Rule.Enabled;
            if (tag == "disabled") return !row.Rule.Enabled;
            return true;
        }
    }

    internal sealed class ProtectionListSearch : DesktopSearch<ProtectionItem>
    {
        protected override bool MatchesText(ProtectionItem item, string query)
        {
            return SearchText.Matches(item.Title, query) || SearchText.Matches(item.Subtitle, query)
                || SearchText.Matches(item.ModuleText, query) || SearchText.Matches(item.AppPath, query);
        }

        protected override bool MatchesStatus(ProtectionItem item, string tag)
        {
            if (tag == "active") return item.Enabled && !item.Paused;
            if (tag == "paused") return item.Enabled && item.Paused;
            if (tag == "disabled") return !item.Enabled;
            return true;
        }
    }

    /// <summary>
    /// A group's displayed pause ends at the latest deadline among its rules.
    /// Polls only touch groups whose visible state has crossed that boundary.
    /// </summary>
    internal sealed class ProtectionPauseIndex
    {
        private struct Deadline
        {
            internal DateTime Until;
            internal ProtectionItem Item;
        }

        private readonly List<Deadline> _deadlines = new List<Deadline>();
        private int _expired;
        private readonly int _enabled;
        private TimeZoneInfo _zone = TimeZoneInfo.Local;
        private string _separator = CultureInfo.CurrentCulture.DateTimeFormat.TimeSeparator;
        internal int Active => _enabled - Paused;
        internal int Paused => _deadlines.Count - _expired;
        internal int Disabled { get; }

        internal ProtectionPauseIndex(List<ProtectionItem> items, DateTime utcNow)
        {
            foreach (var item in items)
            {
                if (!item.Enabled) continue;
                _enabled++;
                var until = DateTime.MinValue;
                foreach (var rule in item.Rules)
                    if (rule.Enabled && rule.PausedUntilUtc > until) until = rule.PausedUntilUtc.Value;

                if (until == DateTime.MinValue) continue;
                _deadlines.Add(new Deadline { Until = until, Item = item });
                if (until <= utcNow) _expired++;
                // A deadline may have passed during grouping and sorting.
                if (item.Paused != (until > utcNow)) ProtectionBuilder.ApplyStatus(item, utcNow);
            }
            Disabled = items.Count - _enabled;
            _deadlines.Sort((left, right) => left.Until.CompareTo(right.Until));
        }

        internal bool Refresh(DateTime utcNow)
        {
            int before = _expired;
            while (_expired < _deadlines.Count && _deadlines[_expired].Until <= utcNow)
                ProtectionBuilder.ApplyStatus(_deadlines[_expired++].Item, utcNow);
            // Handle a local clock adjustment without rebuilding the entire list.
            while (_expired > 0 && _deadlines[_expired - 1].Until > utcNow)
                ProtectionBuilder.ApplyStatus(_deadlines[--_expired].Item, utcNow);

            // The deadline remains UTC when the displayed local time or HH:mm separator changes.
            if (_expired < _deadlines.Count)
            {
                var zone = TimeZoneInfo.Local;
                var separator = CultureInfo.CurrentCulture.DateTimeFormat.TimeSeparator;
                if (!ReferenceEquals(_zone, zone) || _separator != separator)
                {
                    _zone = zone;
                    _separator = separator;
                    for (int i = _expired; i < _deadlines.Count; i++)
                        ProtectionBuilder.ApplyStatus(_deadlines[i].Item, utcNow);
                }
            }
            return before != _expired;
        }
    }
}
