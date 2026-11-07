using System;

namespace EverDefault.App
{
    /// <summary>Case-insensitive substring search shared by all list pages.</summary>
    public static class SearchText
    {
        public static bool Matches(string value, string query)
        {
            return !string.IsNullOrEmpty(value)
                   && value.IndexOf(query ?? string.Empty, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
