using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EverDefault.App
{
    /// <summary>Loads and caches the icon of an application executable for list rows and previews.</summary>
    internal static class AppIcons
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, ImageSource> Cache =
            new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public static ImageSource Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            var key = path.Trim();
            lock (Sync)
            {
                ImageSource cached;
                if (Cache.TryGetValue(key, out cached))
                    return cached;
            }

            ImageSource source = null;
            try
            {
                if (System.IO.File.Exists(key))
                {
                    using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(key))
                    {
                        if (icon != null)
                        {
                            source = Imaging.CreateBitmapSourceFromHIcon(
                                icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            source.Freeze();
                        }
                    }
                }
            }
            catch (Exception)
            {
                source = null;
            }

            lock (Sync)
                Cache[key] = source;

            return source;
        }
    }
}
