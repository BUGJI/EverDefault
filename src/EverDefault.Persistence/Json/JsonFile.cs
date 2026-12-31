using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace EverDefault.Persistence.Json
{
    /// <summary>
    /// Atomic JSON writes. Only absent files count as missing. Never cache defaults after
    /// a transient read failure, as a later save could replace a perfectly valid file.
    /// </summary>
    internal static class JsonFile
    {
        public static T Read<T>(string path) where T : class
        {
            try
            {
                return ReadStrict<T>(path);
            }
            catch (InvalidDataException)
            {
                // Rules/settings may fall back only after the original is safely set aside.
                // If the move fails, let the caller retry instead of overwriting that file.
                var target = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss")
                             + "-" + Guid.NewGuid().ToString("N");
                File.Move(path, target);
                return null;
            }
        }

        /// <summary>
        /// For data such as baselines, where an empty fallback changes the meaning of a
        /// rule. Missing files return null. Invalid content and I/O errors leave the file
        /// untouched and propagate to the caller.
        /// </summary>
        public static T ReadStrict<T>(string path) where T : class
        {
            try
            {
                // Let the strict decoder consume its own UTF-8 preamble. Otherwise
                // StreamReader's BOM detection switches to a replacement decoder.
                using (var stream = new StreamReader(path, new UTF8Encoding(true, true), true))
                using (var reader = new JsonTextReader(stream))
                {
                    var serializer = JsonSerializer.Create(Serializer.Settings);
                    serializer.CheckAdditionalContent = true;
                    var value = serializer.Deserialize<T>(reader);
                    if (value == null)
                        throw new InvalidDataException("Empty or null JSON in " + Path.GetFileName(path));
                    return value;
                }
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid text encoding in " + Path.GetFileName(path), ex);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Invalid JSON in " + Path.GetFileName(path), ex);
            }
        }

        public static void Write<T>(string path, T value)
        {
            WriteAtomic(path, writer => JsonSerializer.Create(Serializer.Settings).Serialize(writer, value));
        }

        // The destination already is a unique unpublished staging name. Avoid
        // nesting a second random suffix and rename, especially on net48 paths.
        internal static void Stage<T>(string path, T value)
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false, true)))
            {
                JsonSerializer.Create(Serializer.Settings).Serialize(writer, value);
                writer.Flush();
                stream.Flush(true);
            }
        }

        /// <summary>Writes to a uniquely named temp file, flushes to disk, then replaces the target.</summary>
        internal static void WriteAtomic(string path, Action<TextWriter> write, bool preserveOriginal = false)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool created = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false, true)))
                    {
                        write(writer);
                        writer.Flush();
                        stream.Flush(true);
                    }
                }

                if (preserveOriginal)
                {
                    // Publish a recovered log and keep the exact source in the same
                    // replacement. Never fall back to overwriting an unarchived file.
                    File.Replace(temp, path, path + ".recovery-" + Guid.NewGuid().ToString("N"));
                }
                else if (File.Exists(path))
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
                created = false;
            }
            finally
            {
                try
                {
                    if (created && File.Exists(temp))
                        File.Delete(temp);
                }
                catch
                {
                    // Best effort: a leftover temp file is harmless.
                }
            }
        }

    }
}
