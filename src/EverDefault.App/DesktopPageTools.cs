using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace EverDefault.App
{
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
                    && !(item.RuleId.HasValue && SearchText.Matches(item.RuleId.Value.ToString("D"), term)))
                    return false;
            return true;
        }

        internal static List<ActivityItem> GroupRows(List<ActivityItem> rows)
        {
            // A relative time such as "just now" is neither a minute nor a stable key.
            var groups = rows.GroupBy(row => new
            {
                row.RuleId, Minute = row.Utc.Ticks / TimeSpan.TicksPerMinute,
                row.Title, row.Detail, row.RawDetail, row.FilterKey, row.IsLogged
            });
            var display = new List<ActivityItem>(rows.Count);
            foreach (var group in groups)
            {
                var first = group.First();
                first.DuplicateCount = group.Count();
                display.Add(first);
            }
            return display;
        }

        internal static List<PaletteCommand> FindCommands(List<PaletteCommand> commands, string query,
            int limit, out int total)
        {
            if (query.Length == 0)
            {
                total = commands.Count;
                return commands.Take(limit).ToList();
            }

            // Keep the original order within a rank. Limit each bucket, not the
            // input, so an exact match beyond the first screen is still reachable.
            var terms = Terms(query);
            var buckets = new List<PaletteCommand>[5];
            total = 0;
            foreach (var command in commands)
            {
                int rank;
                if (string.Equals(command.Title, query, StringComparison.OrdinalIgnoreCase)) rank = 0;
                else if (command.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) rank = 1;
                else if (SearchText.Matches(command.Title, query)) rank = 2;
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
                total++;
                var bucket = buckets[rank] ?? (buckets[rank] = new List<PaletteCommand>());
                if (bucket.Count < limit) bucket.Add(command);
            }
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
