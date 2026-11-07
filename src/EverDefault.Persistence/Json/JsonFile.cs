using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace EverDefault.Persistence.Json
{
    /// <summary>
    /// JSON file read/write with an atomic, durable write and a single corruption policy:
    /// unreadable JSON is quarantined (renamed) instead of crashing the service or being
    /// silently discarded.
    /// </summary>
    internal static class JsonFile
    {
        public static T Read<T>(string path) where T : class
        {
            if (!File.Exists(path))
                return null;

            try
            {
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                return JsonConvert.DeserializeObject<T>(json, Serializer.Settings);
            }
            catch (JsonException)
            {
                Quarantine(path);
                return null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static void Write<T>(string path, T value)
        {
            var json = JsonConvert.SerializeObject(value, Formatting.Indented, Serializer.Settings);
            WriteAtomic(path, json);
        }

        /// <summary>Writes to a uniquely named temp file, flushes to disk, then replaces the target.</summary>
        internal static void WriteAtomic(string path, string content)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(content);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(temp, path, null);
                    }
                    catch (FileNotFoundException)
                    {
                        File.Move(temp, path);
                    }
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                    // Best effort: a leftover temp file is harmless.
                }
            }
        }

        internal static void WriteLinesAtomic(string path, IEnumerable<string> lines)
        {
            var builder = new StringBuilder();
            if (lines != null)
            {
                foreach (var line in lines)
                    builder.AppendLine(line);
            }

            WriteAtomic(path, builder.ToString());
        }

        private static void Quarantine(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return;

                var target = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Move(path, target);
            }
            catch
            {
                // If the file cannot be moved, leave it; the store starts from defaults.
            }
        }
    }
}
