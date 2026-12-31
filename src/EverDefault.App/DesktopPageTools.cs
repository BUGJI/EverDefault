using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace EverDefault.App
{
    // Polling publishes immutable lists. Keep the previous ungrouped result so
    // appending text can narrow it without changing a concurrent CSV export.
    internal sealed class ActivitySearch
    {
        private List<ActivityItem> _rows;
        private List<ActivityItem> _matches;
        private string _query;
        private string _filter;

        internal List<ActivityItem> Filter(List<ActivityItem> rows, string filter, string query)
        {
            query = (query ?? string.Empty).Trim();
            var source = rows;
            if (ReferenceEquals(rows, _rows) && (_filter == filter || _filter == "all") &&
                query.StartsWith(_query, StringComparison.Ordinal))
            {
                if (_filter == filter && query == _query) return _matches;
                source = _matches;
            }

            var terms = DesktopPageTools.Terms(query);
            List<ActivityItem> matches;
            if (filter == "all" && terms.Length == 0 && rows.IndexOf(null) < 0)
                matches = rows;
            else
            {
                matches = new List<ActivityItem>();
                foreach (var row in source)
                    if (DesktopPageTools.Matches(row, filter, terms)) matches.Add(row);
            }
            _rows = rows;
            _matches = matches;
            _query = query;
            _filter = filter;
            return matches;
        }
    }

    // Owned by one palette opening. Narrow the complete set of hits in source
    // order, never the ranked/truncated list that the user currently sees.
    internal sealed class PaletteSearch
    {
        private readonly List<PaletteCommand> _all;
        private readonly List<PaletteCommand> _candidates = new List<PaletteCommand>();
        private string _query = string.Empty;

        internal PaletteSearch(List<PaletteCommand> commands) { _all = commands; }

        internal List<PaletteCommand> Find(string query, int limit, out int total)
        {
            query = (query ?? string.Empty).Trim();
            var source = _query.Length != 0 && query.StartsWith(_query, StringComparison.Ordinal)
                ? _candidates : _all;
            _query = query;
            return DesktopPageTools.ScanCommands(source, query, limit, out total, _candidates);
        }
    }

    internal static class DesktopPageTools
    {
        // Preserve the service's positive-day semantics, including long retention,
        // without allowing its UTC cutoff calculation to underflow.
        internal static bool TryRetention(string input, DateTime utc, out int days)
        {
            return int.TryParse(input, out days) && days > 0 && days <= utc.Ticks / TimeSpan.TicksPerDay;
        }

        internal static string[] Terms(string text)
        {
            return (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        }

        internal static bool Matches(ActivityItem item, string filter, string[] terms)
        {
            if (item == null || (filter != "all" && item.FilterKey != filter))
                return false;
            foreach (var term in terms)
                if (!SearchText.Matches(item.Title, term) && !SearchText.Matches(item.Detail, term)
                    && !SearchText.Matches(item.RuleName, term) && !SearchText.Matches(item.RawDetail, term)
                    && !SearchText.Matches(item.Time, term)
                    && !(item.RuleId.HasValue && CanMatchGuid(term)
                         && SearchText.Matches(item.RuleId.Value.ToString("D"), term)))
                    return false;
            return true;
        }

        // A formatted D identifier only contains hexadecimal digits and hyphens.
        // Do not allocate a 36-character string on every ordinary text miss.
        private static bool CanMatchGuid(string term)
        {
            if (string.IsNullOrEmpty(term)) return true;
            if (term.Length > 36) return false;
            foreach (var c in term)
                if (c != '-' && !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f') &&
                    !(c >= 'A' && c <= 'F')) return false;
            return true;
        }

        private sealed class ActivityKey : IEqualityComparer<ActivityItem>
        {
            internal static readonly ActivityKey Instance = new ActivityKey();

            public bool Equals(ActivityItem a, ActivityItem b)
            {
                return a.RuleId == b.RuleId &&
                    a.Utc.Ticks / TimeSpan.TicksPerMinute == b.Utc.Ticks / TimeSpan.TicksPerMinute &&
                    a.Title == b.Title && a.Detail == b.Detail && a.RawDetail == b.RawDetail &&
                    a.FilterKey == b.FilterKey && a.IsLogged == b.IsLogged;
            }

            public int GetHashCode(ActivityItem row)
            {
                unchecked
                {
                    var hash = row.RuleId.GetHashCode();
                    hash = hash * 31 + (row.Utc.Ticks / TimeSpan.TicksPerMinute).GetHashCode();
                    hash = hash * 31 + (row.Title?.GetHashCode() ?? 0);
                    hash = hash * 31 + (row.Detail?.GetHashCode() ?? 0);
                    hash = hash * 31 + (row.RawDetail?.GetHashCode() ?? 0);
                    hash = hash * 31 + row.FilterKey.GetHashCode();
                    return hash * 31 + row.IsLogged.GetHashCode();
                }
            }
        }

        internal static List<ActivityItem> GroupRows(List<ActivityItem> rows)
        {
            var capacity = Math.Min(rows.Count, 500);
            var display = new List<ActivityItem>(capacity);
            if (rows.Count == 0) return display;
            var counts = new List<int>(capacity);
            var index = new Dictionary<ActivityItem, int>(capacity, ActivityKey.Instance);
            int slot = -1;
            foreach (var row in rows)
            {
                // A burst usually repeats the previous record. Avoid rehashing long
                // raw details and avoid raising change events until counts are final.
                if ((slot < 0 || !ActivityKey.Instance.Equals(display[slot], row)) &&
                    !index.TryGetValue(row, out slot))
                {
                    slot = display.Count;
                    index.Add(row, slot);
                    display.Add(row);
                    counts.Add(0);
                }
                counts[slot]++;
            }
            for (var i = 0; i < display.Count; i++)
                if (display[i].DuplicateCount != counts[i]) display[i].DuplicateCount = counts[i];
            return display;
        }

        internal static List<PaletteCommand> FindCommands(List<PaletteCommand> commands, string query,
            int limit, out int total)
        {
            return ScanCommands(commands, query, limit, out total, null);
        }

        internal static List<PaletteCommand> ScanCommands(List<PaletteCommand> commands, string query,
            int limit, out int total, List<PaletteCommand> candidates)
        {
            if (query.Length == 0)
            {
                total = commands.Count;
                candidates?.Clear();
                return commands.GetRange(0, Math.Max(0, Math.Min(limit, total)));
            }

            // Keep the original order within a rank. Limit each bucket, not the
            // input, so an exact match beyond the first screen is still reachable.
            var terms = Terms(query);
            var buckets = new List<PaletteCommand>[5];
            total = 0;
            for (int i = 0; i < commands.Count; i++)
            {
                var command = commands[i];
                int rank;
                var position = command.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (position == 0) rank = command.Title.Length == query.Length ? 0 : 1;
                else if (position > 0) rank = 2;
                else if (SearchText.Matches(command.Subtitle, query)) rank = 3;
                else
                {
                    if (terms.Length < 2) continue;
                    bool all = true;
                    foreach (var term in terms)
                        if (!SearchText.Matches(command.Title, term) && !SearchText.Matches(command.Subtitle, term))
                        {
                            all = false;
                            break;
                        }
                    if (!all) continue;
                    rank = 4;
                }
                // In a refinement candidates == commands. Writes only go to the
                // current or an earlier slot, leaving unread commands intact.
                if (candidates != null)
                {
                    if (total < candidates.Count) candidates[total] = command;
                    else candidates.Add(command);
                }
                total++;
                var bucket = buckets[rank] ?? (buckets[rank] = new List<PaletteCommand>());
                if (bucket.Count < limit) bucket.Add(command);
            }
            if (candidates != null && candidates.Count > total)
                candidates.RemoveRange(total, candidates.Count - total);
            return buckets.Where(b => b != null).SelectMany(b => b).Take(limit).ToList();
        }

        internal static string CsvCell(string input)
        {
            var value = input ?? string.Empty;
            // Quoting alone does not keep spreadsheet apps from evaluating a cell.
            var start = value.TrimStart();
            if (start.Length > 0 && "=+-@＝＋－＠".IndexOf(start[0]) >= 0)
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        internal static void Export(string path, IReadOnlyList<ActivityItem> rows)
        {
            // Publish only a complete file and never replace an existing export.
            string temp = Path.Combine(Path.GetDirectoryName(path), "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    using (var writer = new StreamWriter(output, new UTF8Encoding(true)))
                    {
                        writer.WriteLine("记录编号,时间(UTC),结果,规则编号,规则名称,标题,说明,原始详情");
                        foreach (var row in rows)
                        {
                            writer.WriteLine(string.Join(",", row.Id.ToString(CultureInfo.InvariantCulture),
                                row.Utc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                                row.IsFailed ? "需要处理" : row.IsBlocked ? "已拦截" : "仅记录",
                                row.RuleId.HasValue ? row.RuleId.Value.ToString("D") : "",
                                CsvCell(row.RuleName), CsvCell(row.Title), CsvCell(row.Detail), CsvCell(row.RawDetail)));
                        }
                    }
                }
                File.Move(temp, path);
                created = false;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }
    }
}
