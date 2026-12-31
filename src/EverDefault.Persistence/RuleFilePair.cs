using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using EverDefault.Core.Model;
using EverDefault.Persistence.Json;
using Newtonsoft.Json;

namespace EverDefault.Persistence
{
    /// <summary>
    /// Two-file commit for the existing rules and baseline formats. Both new images
    /// and a small intent record are flushed before publishing either. Replacing the
    /// baseline is the commit point. Recovery uses only locally configured paths.
    /// </summary>
    internal sealed class RuleFilePair
    {
        private const string Absent = "-";
        private readonly string _rules;
        private readonly string _baselines;
        private readonly Intent _intent;
        private readonly string _nextRules;
        private readonly string _nextBaselines;
        private readonly string _previousRules;
        private string Marker => _rules + ".pending";

        private sealed class Intent
        {
            public int Version { get; set; }
            public Guid Id { get; set; }
            public string OldRules { get; set; }
            public string NewRules { get; set; }
            public string OldBaselines { get; set; }
            public string NewBaselines { get; set; }
        }

        private RuleFilePair(string rules, string baselines, Intent intent)
        {
            _rules = rules;
            _baselines = baselines;
            _intent = intent;
            var suffix = "." + intent.Id.ToString("N");
            _nextRules = rules + suffix + ".next";
            _nextBaselines = baselines + suffix + ".next";
            _previousRules = rules + suffix + ".prev";
        }

        private static FileStream Acquire(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            return File.Open(path + ".pair.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        internal static void Commit(string rulesPath, List<RuleBase> rules,
            string baselinePath, List<BaselineRecord> baselines)
        {
            using (Acquire(rulesPath))
            {
                var pair = Prepare(rulesPath, rules, baselinePath, baselines);
                try
                {
                    pair.PublishRules();
                    pair.PublishBaselines();
                }
                catch (Exception write)
                {
                    try { if (pair.Resolve()) return; }
                    catch (Exception recovery)
                    {
                        throw new AggregateException("配置提交中断。已保留恢复文件，请检查文件权限和磁盘空间后重启后台。",
                            write, recovery);
                    }
                    throw;
                }

                // A locked marker after the last replace must not cause a duplicate retry.
                // Startup can recognize a complete pair without writing either file again.
                pair.Cleanup();
            }
        }

        // Kept as distinct steps so tests can abandon an operation at either file boundary.
        internal static RuleFilePair Prepare(string rulesPath, List<RuleBase> rules,
            string baselinePath, List<BaselineRecord> baselines)
        {
            RequireClean(rulesPath);
            var intent = new Intent
            {
                Version = 1, Id = Guid.NewGuid(),
                OldRules = Fingerprint(rulesPath), OldBaselines = Fingerprint(baselinePath)
            };
            var pair = new RuleFilePair(rulesPath, baselinePath, intent);
            try
            {
                JsonFile.Stage(pair._nextRules, rules);
                JsonFile.Stage(pair._nextBaselines, baselines);
                intent.NewRules = Fingerprint(pair._nextRules);
                intent.NewBaselines = Fingerprint(pair._nextBaselines);
                if (intent.NewRules == Absent || intent.NewBaselines == Absent)
                    throw new IOException("配置临时文件缺失。");
                JsonFile.WriteAtomic(pair.Marker, w => w.Write(JsonConvert.SerializeObject(intent)));
                return pair;
            }
            catch
            {
                TryDelete(pair._nextRules);
                TryDelete(pair._nextBaselines);
                throw;
            }
        }

        internal static void RequireClean(string rulesPath)
        {
            if (Pending(rulesPath + ".pending"))
                throw new IOException("发现未完成的配置提交，请重启后台以恢复。");
        }

        private static bool Pending(string marker)
        {
            try { File.GetAttributes(marker); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal void PublishRules() =>
            Publish(_nextRules, _rules, _intent.OldRules, _previousRules);

        internal void PublishBaselines() =>
            Publish(_nextBaselines, _baselines, _intent.OldBaselines, null);

        private static void Publish(string source, string destination, string expected, string backup)
        {
            if (expected == Absent)
                File.Move(source, destination);
            else
            {
                if (Fingerprint(destination) != expected)
                    throw new IOException("保存期间配置文件已被其他操作更改。");
                File.Replace(source, destination, backup);
            }
        }

        internal static void Recover(string rulesPath, string baselinePath)
        {
            var marker = rulesPath + ".pending";
            if (!Pending(marker)) return;
            using (Acquire(rulesPath))
            {
                if (!Pending(marker)) return;
                Intent intent;
                using (var file = File.OpenRead(marker))
                using (var reader = new StreamReader(file))
                {
                    if (file.Length > 4096) throw Unrecognized();
                    intent = JsonConvert.DeserializeObject<Intent>(reader.ReadToEnd());
                }

                if (intent == null || intent.Version != 1 || intent.Id == Guid.Empty ||
                    intent.OldRules == null || intent.OldBaselines == null ||
                    intent.NewRules?.Length != 44 || intent.NewBaselines?.Length != 44)
                    throw Unrecognized();

                new RuleFilePair(rulesPath, baselinePath, intent).Resolve();
            }
        }

        private bool Resolve()
        {
            var rules = Fingerprint(_rules);
            var baselines = Fingerprint(_baselines);
            var complete = rules == _intent.NewRules && baselines == _intent.NewBaselines;
            var untouched = rules == _intent.OldRules && baselines == _intent.OldBaselines;
            if (!complete && !untouched)
            {
                // Never restore over an unrelated edit or use an unverified backup.
                if (rules != _intent.NewRules || baselines != _intent.OldBaselines)
                    throw Unrecognized();
                if (_intent.OldRules == Absent)
                    File.Move(_rules, _nextRules);
                else
                {
                    if (Fingerprint(_previousRules) != _intent.OldRules) throw Unrecognized();
                    File.Replace(_previousRules, _rules, null);
                }
            }
            Cleanup();
            return complete;
        }

        private void Cleanup()
        {
            TryDelete(Marker);
            TryDelete(_previousRules);
            TryDelete(_nextRules);
            TryDelete(_nextBaselines);
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static InvalidDataException Unrecognized() => new InvalidDataException(
            "未完成的配置提交与磁盘内容不符。原件和恢复文件均已保留，请核对后再启动。");

        private static string Fingerprint(string path)
        {
            try
            {
                using (var file = File.OpenRead(path))
                using (var sha = SHA256.Create())
                    return Convert.ToBase64String(sha.ComputeHash(file));
            }
            catch (FileNotFoundException) { return Absent; }
            catch (DirectoryNotFoundException) { return Absent; }
        }
    }
}
