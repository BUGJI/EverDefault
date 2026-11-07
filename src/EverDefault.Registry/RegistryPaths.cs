namespace EverDefault.Registry
{
    /// <summary>Registry paths shared by UserChoice, association reads, and the rule handlers.</summary>
    public static class RegistryPaths
    {
        public const string FileExts =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

        public const string UrlAssociations =
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations";

        public const string Classes = @"Software\Classes";

        public const string HkcuPrefix = @"HKEY_CURRENT_USER\";

        public const string HkcuFileExts = HkcuPrefix + FileExts;

        public const string HkcuUrlAssociations = HkcuPrefix + UrlAssociations;

        public const string HkcuClasses = HkcuPrefix + Classes;
    }
}
